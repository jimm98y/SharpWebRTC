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

using System;
using System.Collections.Generic;
using SharpWebRTC.SDP;

namespace SharpWebRTC
{
    /// <summary>
    /// A depacketizer of the access units of a codec, of its buffer and its count of those dropped: of
    /// <see cref="IRtpDepacketizer"/>, of <see cref="FramePacketizers.AccessUnits"/>.
    /// </summary>
    internal interface IFrameDepacketizer
    {
        AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker);

        /// <summary>The last frame made whole, its first <see cref="Length"/> bytes.</summary>
        byte[] Buffer { get; }

        int Length { get; }

        /// <summary>The frames dropped so far, of packets lost.</summary>
        int Dropped { get; }
    }

    /// <summary>
    /// The packetizers and depacketizers of <see cref="PeerConnectionOptions"/> at first, of their encoding names: H.264,
    /// H.265, AV1, VP9 and VP8 of their payload formats; Opus, G.711 and G.722 a frame a packet, as it is.
    /// </summary>
    internal static class FramePacketizers
    {
        internal static IDictionary<string, Func<RtpFormat, IRtpPacketizer>> CreatePacketizers() =>
            new Dictionary<string, Func<RtpFormat, IRtpPacketizer>>(StringComparer.OrdinalIgnoreCase)
            {
                ["H264"] = format => new H26xPacketizer(false),
                ["H265"] = format => new H26xPacketizer(true),
                ["AV1"] = format => new Av1Packetizer(),
                ["VP9"] = format => new Vp9Packetizer(),
                ["VP8"] = format => new Vp8Packetizer(),
                ["opus"] = format => FramePacketizer.Instance,
                ["PCMU"] = format => FramePacketizer.Instance,
                ["PCMA"] = format => FramePacketizer.Instance,
                ["G722"] = format => FramePacketizer.Instance,
            };

        internal static IDictionary<string, Func<RtpFormat, IRtpDepacketizer>> CreateDepacketizers() =>
            new Dictionary<string, Func<RtpFormat, IRtpDepacketizer>>(StringComparer.OrdinalIgnoreCase)
            {
                ["H264"] = format => new AccessUnits(new H26xDepacketizer(false)),
                ["H265"] = format => new AccessUnits(new H26xDepacketizer(true)),
                ["AV1"] = format => new AccessUnits(new Av1Depacketizer()),
                ["VP9"] = format => new AccessUnits(new Vp9Depacketizer()),
                ["VP8"] = format => new AccessUnits(new Vp8Depacketizer()),
                ["opus"] = format => FramePacket.Instance,
                ["PCMU"] = format => FramePacket.Instance,
                ["PCMA"] = format => FramePacket.Instance,
                ["G722"] = format => FramePacket.Instance,
            };

        // a frame a packet, of no marker
        private sealed class FramePacketizer : IRtpPacketizer
        {
            internal static readonly FramePacketizer Instance = new FramePacketizer();

            public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRtpPayloadWriter writer) => writer.Write(frame, timestamp, false);
        }

        // a packet a frame: its payload
        private sealed class FramePacket : IRtpDepacketizer
        {
            internal static readonly FramePacket Instance = new FramePacket();

            public void Depacketize(RtpPacketEventArgs packet, IRtpFrameSink sink)
            {
                if (packet.PayloadCount > 0)
                    sink.Frame(packet.Buffer, packet.PayloadOffset, packet.PayloadCount, packet.Timestamp);
            }
        }

        // of a depacketizer of access units: each whole, and each dropped
        internal sealed class AccessUnits : IRtpDepacketizer
        {
            private readonly IFrameDepacketizer _depacketizer;

            internal AccessUnits(IFrameDepacketizer depacketizer) => _depacketizer = depacketizer;

            public void Depacketize(RtpPacketEventArgs packet, IRtpFrameSink sink)
            {
                int dropped = _depacketizer.Dropped;
                var state = _depacketizer.Add(new ReadOnlySpan<byte>(packet.Buffer, packet.PayloadOffset, packet.PayloadCount), packet.SequenceNumber, packet.Timestamp, packet.Marker);
                if (_depacketizer.Dropped != dropped)
                    sink.Lost();
                if (state == AccessUnitState.Complete)
                    sink.Frame(_depacketizer.Buffer, 0, _depacketizer.Length, packet.Timestamp);
            }
        }
    }
}
