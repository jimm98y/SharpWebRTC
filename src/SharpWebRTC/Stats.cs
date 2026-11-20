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

namespace SharpWebRTC
{
    /// <summary>
    /// What a connection did, as of the time it was asked (<see cref="PeerConnection.GetStats"/>): of the transport, of each
    /// source received and each track that sends, and of each data channel - as WebRTC's RTCStatsReport has it, of its
    /// transport, inbound-rtp, outbound-rtp, remote-inbound-rtp and data-channel stats.
    /// </summary>
    public sealed class PeerConnectionStats
    {
        public DateTime Timestamp { get; internal set; }

        public PeerConnectionState State { get; internal set; }

        /// <summary>The selected pair of ICE: its local and remote candidates; null of none.</summary>
        public string LocalCandidate { get; internal set; }
        public string RemoteCandidate { get; internal set; }

        /// <summary>What the path to the peer takes, of bits each second: <see cref="PeerConnection.EstimatedBitrate"/>.</summary>
        public long EstimatedBitrate { get; internal set; }

        /// <summary>The packets of video its pacer holds, waiting for the rate: of a queue that grows, more sent than the path takes.</summary>
        public int PacedPackets { get; internal set; }

        /// <summary>The round trip, of the peer's last report of a track that sends; null of none.</summary>
        public TimeSpan? RoundTripTime { get; internal set; }

        public IReadOnlyList<InboundRtpStats> Inbound { get; internal set; } = Array.Empty<InboundRtpStats>();

        public IReadOnlyList<OutboundRtpStats> Outbound { get; internal set; } = Array.Empty<OutboundRtpStats>();

        public IReadOnlyList<DataChannelStats> DataChannels { get; internal set; } = Array.Empty<DataChannelStats>();
    }

    /// <summary>Of a source received: what came of it, and what was lost, sent again or recovered.</summary>
    public sealed class InboundRtpStats
    {
        public MediaTrack Track { get; internal set; }
        public uint Ssrc { get; internal set; }

        /// <summary>Of simulcast, the RID of its layer; else null.</summary>
        public string Rid { get; internal set; }

        /// <summary>The packets received, those sent again and those recovered of FEC with them.</summary>
        public long PacketsReceived { get; internal set; }

        /// <summary>The bytes of their payloads.</summary>
        public long BytesReceived { get; internal set; }

        /// <summary>Of the last report of it, those lost of all expected (RFC 3550 6.4.1): of 0, of none yet.</summary>
        public long PacketsLost { get; internal set; }

        /// <summary>Of the last report of it, the jitter of its arrivals.</summary>
        public TimeSpan Jitter { get; internal set; }

        /// <summary>The NACKs sent of its losses (RFC 4585 6.2.1).</summary>
        public long NacksSent { get; internal set; }

        /// <summary>The packets of it received of RTX (RFC 4588).</summary>
        public long RetransmittedPacketsReceived { get; internal set; }

        /// <summary>The packets of FEC received of it, and those recovered of FEC and of RED's redundancy.</summary>
        public long FecPacketsReceived { get; internal set; }
        public long PacketsRecovered { get; internal set; }

        public DateTime? LastPacketReceived { get; internal set; }
    }

    /// <summary>Of a track that sends: what went, what the peer asked for, and what its reports tell of it.</summary>
    public sealed class OutboundRtpStats
    {
        public MediaTrack Track { get; internal set; }

        /// <summary>Of simulcast sent, the RID of its layer; else null.</summary>
        public string Rid { get; internal set; }

        public uint Ssrc { get; internal set; }

        /// <summary>The source of its retransmissions of RTX.</summary>
        public uint RtxSsrc { get; internal set; }

        public long PacketsSent { get; internal set; }

        /// <summary>The bytes of their payloads.</summary>
        public long BytesSent { get; internal set; }

        public long RetransmittedPacketsSent { get; internal set; }
        public long NacksReceived { get; internal set; }
        public long PliCount { get; internal set; }
        public long FirCount { get; internal set; }

        /// <summary>Of the peer's last report of it (remote-inbound-rtp): those lost, of all, and of the last interval.</summary>
        public long RemotePacketsLost { get; internal set; }
        public double RemoteFractionLost { get; internal set; }
        public TimeSpan RemoteJitter { get; internal set; }

        /// <summary>The round trip of the peer's last report of it (RFC 3550 6.4.1); null of none.</summary>
        public TimeSpan? RoundTripTime { get; internal set; }
    }

    /// <summary>Of a data channel: what was sent and received of it.</summary>
    public sealed class DataChannelStats
    {
        public string Label { get; internal set; }
        public ushort Id { get; internal set; }
        public string State { get; internal set; }
        public long MessagesSent { get; internal set; }
        public long BytesSent { get; internal set; }
        public long MessagesReceived { get; internal set; }
        public long BytesReceived { get; internal set; }
    }

    // of a source received, its counts, of the connection's _sync held
    internal sealed class InboundCounters
    {
        public MediaTrack Track;
        public int ClockRate;
        public long Packets, Bytes, Retransmitted, Fec, Recovered;
        public DateTime LastArrival;
        public SharpRTCP.ReportBlock Report;
    }
}
