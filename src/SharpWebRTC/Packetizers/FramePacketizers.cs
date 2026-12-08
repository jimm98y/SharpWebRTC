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
using SharpRTP;
using SharpWebRTC.SDP;

namespace SharpWebRTC
{
    /// <summary>
    /// The packetizers and depacketizers of <see cref="PeerConnectionOptions"/> at first: SharpRTP's, of their encoding
    /// names, each made of the format of the SDP it was negotiated of.
    /// </summary>
    internal static class FramePacketizers
    {
        /// <summary>A format of SDP as SharpRTP takes it: of its name, clock rate, channels and parameters.</summary>
        internal static RTPPayloadFormat PayloadFormat(RtpFormat format) =>
            new RTPPayloadFormat(format.Name, format.ClockRate, Math.Max(1, format.Channels), format.Parameters);

        internal static IDictionary<string, Func<RtpFormat, IRTPPacketizer>> CreatePacketizers()
        {
            var packetizers = new Dictionary<string, Func<RtpFormat, IRTPPacketizer>>(StringComparer.OrdinalIgnoreCase);
            foreach (var codec in RTPPayloadFormats.Packetizers)
            {
                var create = codec.Value;
                packetizers[codec.Key] = format => create(PayloadFormat(format), null);
            }
            return packetizers;
        }

        internal static IDictionary<string, Func<RtpFormat, IRTPDepacketizer>> CreateDepacketizers()
        {
            var depacketizers = new Dictionary<string, Func<RtpFormat, IRTPDepacketizer>>(StringComparer.OrdinalIgnoreCase);
            foreach (var codec in RTPPayloadFormats.Depacketizers)
            {
                var create = codec.Value;
                depacketizers[codec.Key] = format => create(PayloadFormat(format));
            }
            return depacketizers;
        }
    }
}
