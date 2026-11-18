// SharpWebRTC
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace SharpWebRTC
{
    /// <summary>
    /// The RTP header extensions this side negotiates (RFC 8285), of the IDs it offers each of unless one is negotiated, and
    /// those its packets carry, of the one-byte form.
    /// </summary>
    internal sealed class RtpExtensions
    {
        public const string Mid = "urn:ietf:params:rtp-hdrext:sdes:mid";
        public const string TransportSequence = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";
        // of simulcast, the RID of the packets of a layer, and of their retransmissions (RFC 8852 3.3, 3.4)
        public const string Rid = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
        public const string RepairedRid = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";

        // of what is offered, of each its ID, unless one was negotiated
        public static readonly (string Uri, int Id)[] Supported = { (Mid, 1), (TransportSequence, 3), (Rid, 10), (RepairedRid, 11) };

        public static readonly RtpExtensions None = new RtpExtensions(0, Array.Empty<byte>(), 0);

        private RtpExtensions(int midId, byte[] mid, int transportSequenceId)
        {
            MidId = midId;
            MidValue = mid;
            TransportSequenceId = transportSequenceId;
            int elements = (midId != 0 ? 1 + mid.Length : 0) + (transportSequenceId != 0 ? 3 : 0);
            Length = elements == 0 ? 0 : 4 + (elements + 3) / 4 * 4;
        }

        public int MidId { get; }
        public byte[] MidValue { get; }
        public int TransportSequenceId { get; }

        /// <summary>The bytes of the extension block after the fixed header, its padding with it; 0 of none.</summary>
        public int Length { get; }

        /// <summary>
        /// Of a media description negotiated - the peer's offer, or its answer - and the track's mid, what its packets carry:
        /// those of the one-byte form (IDs 1 to 14), of a mid of 1 to 16 bytes.
        /// </summary>
        public static RtpExtensions Of(MediaDescription media, string mid)
        {
            int midId = RtpDemux.ExtensionId(media, Mid);
            byte[] value = Encoding.ASCII.GetBytes(mid ?? "");
            if (midId > 14 || value.Length == 0 || value.Length > 16)
                midId = 0;
            int transportSequenceId = RtpDemux.ExtensionId(media, TransportSequence);
            if (transportSequenceId > 14)
                transportSequenceId = 0;
            return midId == 0 && transportSequenceId == 0 ? None : new RtpExtensions(midId, value, transportSequenceId);
        }

        /// <summary>Of a media description of the peer's, the supported extensions it has, of its IDs (RFC 8285 6).</summary>
        public static List<(int Id, string Uri)> Answered(MediaDescription media)
        {
            var answered = new List<(int, string)>();
            foreach (var (uri, _) in Supported)
            {
                int id = RtpDemux.ExtensionId(media, uri);
                if (id != 0)
                    answered.Add((id, uri));
            }
            return answered;
        }

        /// <summary>Of each extension supported, the ID negotiated of it, else its own, of none negotiated of another.</summary>
        public static List<(int Id, string Uri)> Offered(IReadOnlyDictionary<string, int> negotiated)
        {
            var offered = new List<(int, string)>();
            foreach (var (uri, id) in Supported)
            {
                if (negotiated.TryGetValue(uri, out int own))
                {
                    offered.Add((own, uri));
                    continue;
                }
                int free = id;
                while (free <= 14 && (InUse(negotiated, free) || offered.Exists(o => o.Item1 == free)))
                    free++;
                if (free <= 14)
                    offered.Add((free, uri));
            }
            return offered;
        }

        private static bool InUse(IReadOnlyDictionary<string, int> negotiated, int id)
        {
            foreach (var pair in negotiated)
            {
                if (pair.Value == id)
                    return true;
            }
            return false;
        }

        /// <summary>The extension block, after the fixed header: of the profile 0xBEDE, its elements, padded.</summary>
        public void Write(Span<byte> block, ushort transportSequence)
        {
            BinaryPrimitives.WriteUInt16BigEndian(block, 0xBEDE);
            BinaryPrimitives.WriteUInt16BigEndian(block.Slice(2), (ushort)((Length - 4) / 4));
            int at = 4;
            if (MidId != 0)
            {
                block[at++] = (byte)((MidId << 4) | (MidValue.Length - 1));
                MidValue.CopyTo(block.Slice(at));
                at += MidValue.Length;
            }
            if (TransportSequenceId != 0)
            {
                block[at++] = (byte)((TransportSequenceId << 4) | 1);
                BinaryPrimitives.WriteUInt16BigEndian(block.Slice(at), transportSequence);
                at += 2;
            }
            block.Slice(at, Length - at).Clear();
        }
    }
}
