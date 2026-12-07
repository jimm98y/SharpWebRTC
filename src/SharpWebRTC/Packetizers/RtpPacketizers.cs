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

namespace SharpWebRTC
{
    /// <summary>
    /// The packets of an encoded frame of a codec, of <see cref="PeerConnection.SendFrame(MediaTrack, ReadOnlySpan{byte}, uint, int)"/>:
    /// one made of <see cref="PeerConnectionOptions.Packetizers"/> a track, a layer of simulcast and a payload type, used of
    /// one thread at a time.
    /// </summary>
    public interface IRtpPacketizer
    {
        /// <summary>
        /// A frame's payloads, each written to the writer, of the RTP timestamp given or of others its codec's format says;
        /// the last of the frame marked, as the format says.
        /// </summary>
        /// <returns>False where the writer did not send a packet of it.</returns>
        bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRtpPayloadWriter writer);
    }

    /// <summary>Where a packetizer's payloads go: packets of the track, the layer and the payload type it was made of.</summary>
    public interface IRtpPayloadWriter
    {
        /// <summary>
        /// The largest payload a packet is to take: of a datagram of 1200 bytes, room for the RTP header, its extensions, the
        /// SRTP tag, and what RTX and FEC wrap a packet in.
        /// </summary>
        int MaxPayload { get; }

        /// <summary>
        /// Sends a payload, of its RTP timestamp and marker. False of none sent, as
        /// <see cref="PeerConnection.SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>. The payload is the
        /// packetizer's again once it returns.
        /// </summary>
        bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker);
    }

    /// <summary>
    /// The encoded frames of the packets of a source, of <see cref="PeerConnection.FrameReceived"/>: one made of
    /// <see cref="PeerConnectionOptions.Depacketizers"/> a source and a payload type, given its packets in order - reordered,
    /// of the retransmissions of those lost in their places - on one thread at a time.
    /// </summary>
    public interface IRtpDepacketizer
    {
        /// <summary>
        /// A packet: of each frame it makes whole, <see cref="IRtpFrameSink.Frame"/>; of one dropped, of a packet lost,
        /// <see cref="IRtpFrameSink.Lost"/>. The packet and its buffer are the connection's own again once it returns.
        /// </summary>
        void Depacketize(RtpPacketEventArgs packet, IRtpFrameSink sink);
    }

    /// <summary>Where a depacketizer's frames go: <see cref="PeerConnection.FrameReceived"/>.</summary>
    public interface IRtpFrameSink
    {
        /// <summary>A frame whole, of its bytes - the depacketizer's own again once it returns - and its RTP timestamp.</summary>
        void Frame(byte[] buffer, int offset, int count, uint timestamp);

        /// <summary>A frame dropped, of a packet lost: of a video track, a key frame asked for of it.</summary>
        void Lost();
    }
}
