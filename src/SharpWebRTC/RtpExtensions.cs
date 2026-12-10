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
using System.Linq;
using System.Text;

namespace SharpWebRTC
{
    /// <summary>
    /// The RTP header extensions this side negotiates (RFC 8285), with the ID it offers for each unless one has been
    /// negotiated, and the extensions its packets carry, in the one-byte form.
    /// </summary>
    internal sealed class RtpExtensions
    {
        public const string Mid = "urn:ietf:params:rtp-hdrext:sdes:mid";
        public const string TransportSequence = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";
        // for simulcast, the RID of a layer's packets and of their retransmissions (RFC 8852 3.3, 3.4)
        public const string Rid = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
        public const string RepairedRid = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";
        // the time a packet was sent, in 24-bit 6.18 fixed-point seconds (for the receiver's REMB estimates)
        public const string AbsSendTime = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";
        // for audio, the level of its packets (RFC 6464); for video, its orientation (3GPP TS 26.114 7.4.5)
        public const string AudioLevel = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";
        public const string VideoOrientation = "urn:3gpp:video-orientation";

        // the offered extensions, each with its ID unless one was negotiated; one with a kind is offered only for that kind of media
        public static readonly (string Uri, int Id, string Kind)[] Supported =
        {
            (Mid, 1, null), (AbsSendTime, 2, null), (TransportSequence, 3, null), (AudioLevel, 4, "audio"), (Rid, 10, "video"),
            (RepairedRid, 11, "video"), (VideoOrientation, 13, "video"),
        };

        public static readonly RtpExtensions None = new RtpExtensions(0, Array.Empty<byte>(), 0, 0, 0, Array.Empty<byte>());

        private RtpExtensions(int midId, byte[] mid, int transportSequenceId, int absSendTimeId, int ridId, byte[] rid)
        {
            MidId = midId;
            MidValue = mid;
            TransportSequenceId = transportSequenceId;
            AbsSendTimeId = absSendTimeId;
            RidId = ridId;
            RidValue = rid;
            int elements = (midId != 0 ? 1 + mid.Length : 0) + (transportSequenceId != 0 ? 3 : 0) + (absSendTimeId != 0 ? 4 : 0) + (ridId != 0 ? 1 + rid.Length : 0);
            Length = elements == 0 ? 0 : 4 + (elements + 3) / 4 * 4;
        }

        public int MidId { get; }
        public byte[] MidValue { get; }
        public int TransportSequenceId { get; }
        public int AbsSendTimeId { get; }
        public int RidId { get; }
        public byte[] RidValue { get; }

        /// <summary>The length in bytes of the extension block after the fixed header, including padding; 0 if there is none.</summary>
        public int Length { get; }

        // the extension's ID in a media description, only if it fits the one-byte form; 0 otherwise
        private static int OneByte(MediaDescription media, string uri)
        {
            int id = RtpDemux.ExtensionId(media, uri);
            return id <= 14 ? id : 0;
        }

        /// <summary>
        /// The extensions a track's packets carry, from the negotiated media description (the peer's offer or answer), the
        /// track's mid and, for simulcast, the layer's RID: only one-byte form extensions (IDs 1 to 14), with a mid and RID
        /// of 1 to 16 bytes.
        /// </summary>
        public static RtpExtensions Of(MediaDescription media, string mid, string rid = null, bool repaired = false, bool transportSequence = true)
        {
            byte[] midValue = Encoding.ASCII.GetBytes(mid ?? "");
            int midId = midValue.Length > 0 && midValue.Length <= 16 ? OneByte(media, Mid) : 0;
            // a layer's retransmissions carry its RID as the repaired RID
            byte[] ridValue = Encoding.ASCII.GetBytes(rid ?? "");
            int ridId = ridValue.Length > 0 && ridValue.Length <= 16 ? OneByte(media, repaired ? RepairedRid : Rid) : 0;
            // if this side does not negotiate transport-wide feedback (PeerConnectionOptions.TransportFeedback), leave it out,
            // even though the peer's offer has it
            int transportSequenceId = transportSequence ? OneByte(media, TransportSequence) : 0;
            int absSendTimeId = OneByte(media, AbsSendTime);
            return midId == 0 && transportSequenceId == 0 && absSendTimeId == 0 && ridId == 0
                ? None : new RtpExtensions(midId, midValue, transportSequenceId, absSendTimeId, ridId, ridValue);
        }

        /// <summary>The supported extensions in one of the peer's media descriptions, with the peer's IDs (RFC 8285 6).</summary>
        public static List<(int Id, string Uri)> Answered(MediaDescription media, bool transportSequence = true)
        {
            var answered = new List<(int, string)>();
            foreach (var (uri, _, kind) in Supported)
            {
                int id = RtpDemux.ExtensionId(media, uri);
                if (id != 0 && (kind == null || kind == media.Kind) && (transportSequence || uri != TransportSequence))
                    answered.Add((id, uri));
            }
            return answered;
        }

        /// <summary>
        /// For each supported extension of the kind, the ID negotiated for it; otherwise its default ID, moved to one that is
        /// not negotiated or offered for another extension.
        /// </summary>
        public static List<(int Id, string Uri)> Offered(IReadOnlyDictionary<string, int> negotiated, string kind, bool transportSequence = true)
        {
            var offered = new List<(int, string)>();
            foreach (var (uri, id, of) in Supported)
            {
                if (!transportSequence && uri == TransportSequence)
                    continue;
                int own;
                if (!negotiated.TryGetValue(uri, out own))
                {
                    // pick an ID, across the whole bundle, that no other extension uses
                    own = id;
                    while (own <= 14 && (InUse(negotiated, own) || Supported.Any(s => s.Uri != uri && s.Id == own && !negotiated.ContainsKey(s.Uri))))
                        own++;
                }
                if ((of == null || of == kind) && own <= 14)
                    offered.Add((own, uri));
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

        /// <summary>The current time in abs-send-time format: 24-bit 6.18 fixed-point seconds.</summary>
        public static uint AbsSendTimeNow() => (uint)((ulong)(TransportFeedback.NowMicroseconds() * (262144 / 1_000_000.0)) & 0xFFFFFF);

        /// <summary>Writes the extension block after the fixed header: the 0xBEDE profile and the elements, padded.</summary>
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
            if (RidId != 0)
            {
                block[at++] = (byte)((RidId << 4) | (RidValue.Length - 1));
                RidValue.CopyTo(block.Slice(at));
                at += RidValue.Length;
            }
            if (TransportSequenceId != 0)
            {
                block[at++] = (byte)((TransportSequenceId << 4) | 1);
                BinaryPrimitives.WriteUInt16BigEndian(block.Slice(at), transportSequence);
                at += 2;
            }
            if (AbsSendTimeId != 0)
            {
                uint time = AbsSendTimeNow();
                block[at++] = (byte)((AbsSendTimeId << 4) | 2);
                block[at++] = (byte)(time >> 16);
                block[at++] = (byte)(time >> 8);
                block[at++] = (byte)time;
            }
            block.Slice(at, Length - at).Clear();
        }
    }
}
