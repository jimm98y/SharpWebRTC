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
    /// A snapshot of a connection's activity at the time it was requested (<see cref="PeerConnection.GetStats"/>): for the
    /// transport, each received source, each sending track and each data channel, matching the transport, inbound-rtp,
    /// outbound-rtp, remote-inbound-rtp and data-channel stats in WebRTC's RTCStatsReport.
    /// </summary>
    public sealed class PeerConnectionStats
    {
        public DateTime Timestamp { get; internal set; }

        public PeerConnectionState State { get; internal set; }

        /// <summary>The local and remote candidates of the selected ICE pair; null if there is none.</summary>
        public string LocalCandidate { get; internal set; }
        public string RemoteCandidate { get; internal set; }

        /// <summary>The estimated capacity of the path to the peer, in bits per second: <see cref="PeerConnection.EstimatedBitrate"/>.</summary>
        public long EstimatedBitrate { get; internal set; }

        /// <summary>The video packets the pacer is holding until the rate allows them; a growing queue means more is sent than the path can carry.</summary>
        public int PacedPackets { get; internal set; }

        /// <summary>The round-trip time from the peer's last report on a sending track; null if there is none.</summary>
        public TimeSpan? RoundTripTime { get; internal set; }

        public IReadOnlyList<InboundRtpStats> Inbound { get; internal set; } = Array.Empty<InboundRtpStats>();

        public IReadOnlyList<OutboundRtpStats> Outbound { get; internal set; } = Array.Empty<OutboundRtpStats>();

        public IReadOnlyList<DataChannelStats> DataChannels { get; internal set; } = Array.Empty<DataChannelStats>();
    }

    /// <summary>Stats for a received source: what arrived, and what was lost, retransmitted or recovered.</summary>
    public sealed class InboundRtpStats
    {
        public MediaTrack Track { get; internal set; }
        public uint Ssrc { get; internal set; }

        /// <summary>For simulcast, the RID of its layer; otherwise null.</summary>
        public string Rid { get; internal set; }

        /// <summary>The packets received, including retransmitted ones and those recovered with FEC.</summary>
        public long PacketsReceived { get; internal set; }

        /// <summary>The total bytes of their payloads.</summary>
        public long BytesReceived { get; internal set; }

        /// <summary>From the last report on it, the cumulative number of expected packets lost (RFC 3550 6.4.1); 0 if there is no report yet.</summary>
        public long PacketsLost { get; internal set; }

        /// <summary>From the last report on it, the interarrival jitter.</summary>
        public TimeSpan Jitter { get; internal set; }

        /// <summary>The NACKs sent for its lost packets (RFC 4585 6.2.1).</summary>
        public long NacksSent { get; internal set; }

        /// <summary>Its packets received through RTX (RFC 4588).</summary>
        public long RetransmittedPacketsReceived { get; internal set; }

        /// <summary>The FEC packets received for it, and the packets recovered from FEC and from RED redundancy.</summary>
        public long FecPacketsReceived { get; internal set; }
        public long PacketsRecovered { get; internal set; }

        public DateTime? LastPacketReceived { get; internal set; }
    }

    /// <summary>Stats for a sending track: what was sent, what the peer requested, and what its reports say about it.</summary>
    public sealed class OutboundRtpStats
    {
        public MediaTrack Track { get; internal set; }

        /// <summary>When sending simulcast, the RID of its layer; otherwise null.</summary>
        public string Rid { get; internal set; }

        public uint Ssrc { get; internal set; }

        /// <summary>The source of its RTX retransmissions.</summary>
        public uint RtxSsrc { get; internal set; }

        public long PacketsSent { get; internal set; }

        /// <summary>The total bytes of their payloads.</summary>
        public long BytesSent { get; internal set; }

        public long RetransmittedPacketsSent { get; internal set; }
        public long NacksReceived { get; internal set; }
        public long PliCount { get; internal set; }
        public long FirCount { get; internal set; }

        /// <summary>From the peer's last report on it (remote-inbound-rtp): packets lost in total, and the fraction lost in the last interval.</summary>
        public long RemotePacketsLost { get; internal set; }
        public double RemoteFractionLost { get; internal set; }
        public TimeSpan RemoteJitter { get; internal set; }

        /// <summary>The round-trip time from the peer's last report on it (RFC 3550 6.4.1); null if there is none.</summary>
        public TimeSpan? RoundTripTime { get; internal set; }
    }

    /// <summary>Stats for a data channel: what was sent and received on it.</summary>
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

    // counters for a received source, accessed while holding the connection's _sync lock
    internal sealed class InboundCounters
    {
        public MediaTrack Track;
        public int ClockRate;
        public long Packets, Bytes, Retransmitted, Fec, Recovered;
        public DateTime LastArrival;
        public SharpRTCP.ReportBlock Report;
    }
}
