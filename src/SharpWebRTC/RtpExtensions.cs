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
        // the time a packet went, of 6.18 seconds of fixed point, of 24 bits (of the receiver's estimates of REMB)
        public const string AbsSendTime = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";
        // of audio, the level of its packets (RFC 6464); of video, its orientation (3GPP TS 26.114 7.4.5)
        public const string AudioLevel = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";
        public const string VideoOrientation = "urn:3gpp:video-orientation";

        // of what is offered, of each its ID, unless one was negotiated; of a kind, of that kind's media alone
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

        /// <summary>The bytes of the extension block after the fixed header, its padding with it; 0 of none.</summary>
        public int Length { get; }

        // of an ID of a media description, the one-byte form's alone: 0 of another
        private static int OneByte(MediaDescription media, string uri)
        {
            int id = RtpDemux.ExtensionId(media, uri);
            return id <= 14 ? id : 0;
        }

        /// <summary>
        /// Of a media description negotiated - the peer's offer, or its answer - the track's mid, and of simulcast the layer's
        /// RID, what its packets carry: those of the one-byte form (IDs 1 to 14), of a mid and RID of 1 to 16 bytes.
        /// </summary>
        public static RtpExtensions Of(MediaDescription media, string mid, string rid = null, bool repaired = false, bool transportSequence = true)
        {
            byte[] midValue = Encoding.ASCII.GetBytes(mid ?? "");
            int midId = midValue.Length > 0 && midValue.Length <= 16 ? OneByte(media, Mid) : 0;
            // of the retransmissions of a layer, its RID as the repaired RID
            byte[] ridValue = Encoding.ASCII.GetBytes(rid ?? "");
            int ridId = ridValue.Length > 0 && ridValue.Length <= 16 ? OneByte(media, repaired ? RepairedRid : Rid) : 0;
            // of transport-wide feedback not negotiated by this side (PeerConnectionOptions.TransportFeedback), none, though
            // the peer's offer has it
            int transportSequenceId = transportSequence ? OneByte(media, TransportSequence) : 0;
            int absSendTimeId = OneByte(media, AbsSendTime);
            return midId == 0 && transportSequenceId == 0 && absSendTimeId == 0 && ridId == 0
                ? None : new RtpExtensions(midId, midValue, transportSequenceId, absSendTimeId, ridId, ridValue);
        }

        /// <summary>Of a media description of the peer's, the supported extensions it has, of its IDs (RFC 8285 6).</summary>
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
        /// Of each extension supported of the kind, the ID negotiated of it, else its own, of none negotiated of another nor
        /// offered of another.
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
                    // of the IDs of the whole bundle, one of no other extension's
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

        /// <summary>The time now, as abs-send-time has it: of 6.18 seconds of fixed point, of 24 bits.</summary>
        public static uint AbsSendTimeNow() => (uint)((ulong)(TransportFeedback.NowMicroseconds() * (262144 / 1_000_000.0)) & 0xFFFFFF);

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
