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

using SharpICE;
using SharpRTCP;
using SharpRTP;
using SharpSCTP;
using SharpSCTP.DataChannels;
using SharpSRTP.DTLS;
using SharpSRTP.DTLSSRTP;
using SharpSRTP.SRTP;
using SharpWebRTC.SDP;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC
{
    /// <summary>The state of a peer connection, as WebRTC's RTCPeerConnectionState names them.</summary>
    public enum PeerConnectionState
    {
        New,
        Connecting,
        Connected,
        Disconnected,
        Failed,
        Closed
    }

    /// <summary>The direction of a media description (RFC 8866 6.7), from this connection's side.</summary>
    public enum MediaDirection
    {
        SendRecv,
        SendOnly,
        RecvOnly,
        Inactive
    }

    /// <summary>Where a connection's offer and answer are, as WebRTC's RTCSignalingState names them (RFC 8829 3.2).</summary>
    public enum SignalingState
    {
        /// <summary>Of no offer under way: it may offer, or answer the peer's.</summary>
        Stable,

        /// <summary>Its offer is the peer's to answer: of <see cref="PeerConnection.SetAnswer"/>.</summary>
        HaveLocalOffer,

        /// <summary>The peer's first offer is being answered: of its candidates, gathered.</summary>
        HaveRemoteOffer,

        /// <summary>
        /// Its offer answered provisionally (RFC 8829 4.1.10.1): of the answer, media and ICE as of a final one, the offer still
        /// the peer's to answer, finally, of <see cref="PeerConnection.SetAnswer(string, bool)"/>.
        /// </summary>
        HaveRemotePrAnswer,

        Closed
    }

    /// <summary>
    /// A media description of the session, of either direction: one added - <see cref="PeerConnection.AddTrack(string, MediaDirection, RtpFormat[])"/> -
    /// that is offered, or that answers a media description of the peer's offer of its kind; or one the peer's offer made, that
    /// receives. Of the formats negotiated, once answered.
    /// </summary>
    public sealed class MediaTrack
    {
        internal MediaTrack(string kind, string mid, IReadOnlyList<RtpFormat> formats, MediaDirection direction, RtpSender sender = null, IReadOnlyList<RtpFormat> localFormats = null)
        {
            Kind = kind;
            Mid = mid;
            Formats = formats;
            _direction = direction;
            Sender = sender;
            LocalFormats = localFormats;
        }

        private volatile MediaDirection _direction;
        private volatile bool _stopped;

        /// <summary>"audio" or "video".</summary>
        public string Kind { get; }

        /// <summary>Its media description's: of one added, null until it is offered or answers one.</summary>
        public string Mid { get; internal set; }

        /// <summary>
        /// Its formats: of one added, those given until negotiated; then those negotiated, of the payload types of the offer -
        /// of one that answered, the offerer's, which it is to send of.
        /// </summary>
        public IReadOnlyList<RtpFormat> Formats { get; internal set; }

        // its formats of RTX (RFC 4588): of each, the payload type it retransmits of ("a=fmtp:<pt> apt=<pt>"); as negotiated,
        // or of one added, those it offers
        internal (int PayloadType, int Apt, RtpFormat Format)[] Rtx { get; private set; } = Array.Empty<(int, int, RtpFormat)>();

        internal void SetRtx(IEnumerable<RtpFormat> formats)
            => Rtx = formats.Select(f => (f.PayloadType, PeerConnection.Apt(f), f)).Where(r => r.Item2 >= 0).ToArray();

        /// <summary>
        /// Of simulcast received (RFC 8853), the RIDs of its layers, as the peer's offer names them - each of a source of its
        /// own, told of by <see cref="RtpPacketEventArgs.Rid"/>; else none.
        /// </summary>
        public IReadOnlyList<string> Rids => Layers.Select(l => l.Name).ToList();

        // of simulcast received, of each layer, its RID - of its bytes, as the header extension has it - and its source, once
        // bound; and of each source of retransmissions, the one it repairs
        internal (byte[] Rid, string Name)[] Layers { get; private set; } = Array.Empty<(byte[], string)>();
        private readonly Dictionary<uint, string> _layerOfSsrc = new Dictionary<uint, string>();
        private readonly Dictionary<string, uint> _ssrcOfLayer = new Dictionary<string, uint>();
        private readonly Dictionary<uint, uint> _repaired = new Dictionary<uint, uint>();

        internal void SetLayers(IEnumerable<string> rids)
        {
            Layers = rids.Select(r => (System.Text.Encoding.ASCII.GetBytes(r), r)).ToArray();
        }

        // the layer of the RID's bytes, of none, null
        private string LayerOf(ReadOnlySpan<byte> rid)
        {
            var layers = Layers;
            for (int i = 0; i < layers.Length; i++)
            {
                if (rid.SequenceEqual(layers[i].Rid))
                    return layers[i].Name;
            }
            return null;
        }

        // of a packet of a RID, its source the layer's; bound once
        internal void BindLayer(ReadOnlySpan<byte> rid, uint ssrc)
        {
            lock (_layerOfSsrc)
            {
                if (_layerOfSsrc.ContainsKey(ssrc) || _layerOfSsrc.Count >= 64)
                    return;
                string layer = LayerOf(rid);
                if (layer == null)
                    return;
                _layerOfSsrc[ssrc] = layer;
                _ssrcOfLayer[layer] = ssrc;
            }
        }

        // the layer of a source, of null of none
        internal string RidOf(uint ssrc)
        {
            if (Layers.Length == 0)
                return null;
            lock (_layerOfSsrc)
                return _layerOfSsrc.TryGetValue(ssrc, out string layer) ? layer : null;
        }

        // of a source of retransmissions, the source it repairs: of its repaired RID, once, bound
        internal bool TryGetRepaired(uint rtxSsrc, ReadOnlySpan<byte> repairedRid, out uint media)
        {
            lock (_layerOfSsrc)
            {
                if (_repaired.TryGetValue(rtxSsrc, out media))
                    return true;
                string layer = repairedRid.IsEmpty ? null : LayerOf(repairedRid);
                if (layer == null || !_ssrcOfLayer.TryGetValue(layer, out media) || _repaired.Count >= 64)
                    return false;
                _repaired[rtxSsrc] = media;
                return true;
            }
        }

        // its formats of FEC as negotiated, of what it receives: RED (RFC 2198) and ULPFEC (RFC 5109), their payload types
        internal RtpFormat[] Fec { get; private set; } = Array.Empty<RtpFormat>();
        internal int RedPayloadType { get; private set; } = -1;
        internal int UlpfecPayloadType { get; private set; } = -1;

        internal void SetFec(IEnumerable<RtpFormat> formats)
        {
            Fec = formats.ToArray();
            RedPayloadType = Fec.FirstOrDefault(f => string.Equals(f.Name, "red", StringComparison.OrdinalIgnoreCase))?.PayloadType ?? -1;
            UlpfecPayloadType = Fec.FirstOrDefault(f => string.Equals(f.Name, "ulpfec", StringComparison.OrdinalIgnoreCase))?.PayloadType ?? -1;
        }

        internal bool IsFec(int payloadType) => payloadType == RedPayloadType || payloadType == UlpfecPayloadType;

        // of an RTX payload type, the one it retransmits of; -1 of none
        internal int AptOf(int payloadType)
        {
            var rtx = Rtx;
            for (int i = 0; i < rtx.Length; i++)
            {
                if (rtx[i].PayloadType == payloadType)
                    return rtx[i].Apt;
            }
            return -1;
        }

        // of a payload type, the RTX one of it; -1 of none
        internal int RtxOf(int payloadType)
        {
            var rtx = Rtx;
            for (int i = 0; i < rtx.Length; i++)
            {
                if (rtx[i].Apt == payloadType)
                    return rtx[i].PayloadType;
            }
            return -1;
        }

        /// <summary>
        /// The direction this connection asks for it, in the descriptions it writes. Of a new one, it is negotiated of the next
        /// offer or answer - <see cref="PeerConnection.NegotiationNeeded"/> - and <see cref="CurrentDirection"/> is as it was
        /// until then.
        /// </summary>
        public MediaDirection Direction
        {
            get => _direction;
            set
            {
                if (_direction == value)
                    return;
                _direction = value;
                DirectionChanged?.Invoke(this);
            }
        }

        /// <summary>The direction last negotiated of it: null until its offer is answered; of one rejected or stopped, inactive.</summary>
        public MediaDirection? CurrentDirection { get; internal set; }

        /// <summary>Whether it is negotiated to send: sendrecv or sendonly, and neither rejected nor stopped.</summary>
        public bool IsSending => !IsStopped && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.SendOnly);

        /// <summary>Whether it is negotiated to receive: sendrecv or recvonly, and neither rejected nor stopped.</summary>
        public bool IsReceiving => !IsStopped && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.RecvOnly);

        /// <summary>
        /// Whether it is stopped, for good: of <see cref="Stop"/>, of an answer that rejected it, or of an offer of the peer's
        /// of its media description of a port of 0. It neither sends nor receives; its media description is of a port of 0 in
        /// the offers and answers after.
        /// </summary>
        public bool IsStopped { get => _stopped; internal set => _stopped = value; }

        /// <summary>
        /// Stops it, for good: it sends nothing more - a BYE of its source, of one that sent - and receives nothing more; its
        /// media description is of a port of 0 in the next offer or answer (<see cref="PeerConnection.NegotiationNeeded"/>).
        /// </summary>
        public void Stop()
        {
            if (_stopped)
                return;
            _stopped = true;
            Stopping?.Invoke(this);
        }

        // of its connection: told of a new direction, and of its stopping
        internal Action<MediaTrack> DirectionChanged;
        internal Action<MediaTrack> Stopping;

        /// <summary>The source of the packets it sends, of its own from the first, whether it sends yet or not.</summary>
        public uint LocalSsrc => Sender?.Ssrc ?? 0;

        /// <summary>Of one offered, whether the answer rejected it: of its port 0, of none of its formats, or of no direction left. It is stopped too.</summary>
        public bool IsRejected { get; internal set; }

        internal RtpSender Sender { get; }

        // of simulcast sent (RFC 8853), its layers: the first of its own source, the rest each of one of theirs; of each, the
        // extensions of its packets - its RID - and of its retransmissions - of the repaired RID - and whether the peer takes it
        internal SendLayer[] SendLayers { get; set; } = Array.Empty<SendLayer>();

        // its sources that send: of each layer, else its own
        internal int SenderCount => SendLayers.Length > 0 ? SendLayers.Length : (Sender != null ? 1 : 0);

        internal RtpSender SenderAt(int index) => SendLayers.Length > 0 ? SendLayers[index].Sender : Sender;

        // whether a source of its own is the one given, of its packets or its retransmissions
        internal bool UsesSsrc(uint ssrc)
        {
            for (int i = 0; i < SenderCount; i++)
            {
                // of a layer's source not made yet, none
                var sender = SenderAt(i);
                if (sender != null && (sender.Ssrc == ssrc || sender.RtxSsrc == ssrc))
                    return true;
            }
            return false;
        }

        /// <summary>Of simulcast sent, the RIDs of its layers; of those the peer takes, <see cref="IsLayerSending"/>.</summary>
        public IReadOnlyList<string> SendRids => SendLayers.Select(l => l.Rid).ToList();

        /// <summary>Of simulcast sent, whether the peer's description took the layer of the RID.</summary>
        public bool IsLayerSending(string rid) => SendLayers.Any(l => l.Rid == rid && l.Active);

        // when a key frame was last asked of it, of the Stopwatch's ticks
        internal long KeyFrameRequestedAt;

        // of one added, the formats given, which an offer's are matched against; null of one the offer made
        internal IReadOnlyList<RtpFormat> LocalFormats { get; }

        // the header extensions its packets carry, of its media description as negotiated; swapped whole of each negotiation
        internal volatile RtpExtensions Extensions = RtpExtensions.None;

        // what "a=msid" names it of, of one that sends
        internal string Id { get; } = Guid.NewGuid().ToString("N");

        /// <summary>The sources whose packets came on it, as they came.</summary>
        public IReadOnlyList<uint> Ssrcs { get { lock (_ssrcs) return _ssrcs.ToList(); } }
        internal readonly List<uint> _ssrcs = new List<uint>();

        public RtpFormat GetFormat(int payloadType)
        {
            // of each packet, twice: of no closure
            var formats = Formats;
            for (int i = 0; i < formats.Count; i++)
            {
                if (formats[i].PayloadType == payloadType)
                    return formats[i];
            }
            return null;
        }

        public override string ToString() => $"{Kind} {Mid}: {string.Join(", ", Formats)}";
    }

    // of a track of simulcast sent, a layer of it
    internal sealed class SendLayer
    {
        public string Rid;
        public RtpSender Sender;
        public volatile RtpExtensions Extensions = RtpExtensions.None;
        public volatile RtpExtensions RtxExtensions = RtpExtensions.None;
        public volatile bool Active;
    }

    /// <summary>
    /// An encoded frame received whole, of <see cref="PeerConnection.FrameReceived"/>: of H.264, H.265 and H.266 Annex B, of
    /// start codes of 4 bytes; of AV1 a temporal unit, its OBUs of their size fields, a temporal delimiter first; of VP9 a
    /// frame, or a superframe; of VP8 a frame; of Opus, G.711 and G.722 a packet's payload - as SharpRTP's depacketizers make
    /// them. It and its buffer are the connection's own again once the event returns, of the next frame: what is kept of
    /// them is to be copied.
    /// </summary>
    public sealed class EncodedFrameEventArgs : EventArgs
    {
        internal EncodedFrameEventArgs()
        {
        }

        internal EncodedFrameEventArgs Set(RtpPacketEventArgs packet, byte[] buffer, int offset, int count, uint timestamp)
        {
            Track = packet.Track;
            Format = packet.Format;
            Buffer = buffer;
            Offset = offset;
            Count = count;
            Timestamp = timestamp;
            Ssrc = packet.Ssrc;
            Rid = packet.Rid;
            return this;
        }

        public MediaTrack Track { get; private set; }

        /// <summary>The format of its payload type.</summary>
        public RtpFormat Format { get; private set; }

        public byte[] Buffer { get; private set; }
        public int Offset { get; private set; }
        public int Count { get; private set; }

        /// <summary>Its RTP timestamp.</summary>
        public uint Timestamp { get; private set; }

        /// <summary>The source it came of.</summary>
        public uint Ssrc { get; private set; }

        /// <summary>Of simulcast received, the RID of the layer it is of (RFC 8853); else null.</summary>
        public string Rid { get; private set; }
    }

    /// <summary>
    /// An RTP packet received, its SRTP undone: the whole packet, its header with it. It and its buffer are the connection's
    /// own again once the event returns, of the next packet: what is kept of them is to be copied.
    /// </summary>
    public sealed class RtpPacketEventArgs : EventArgs
    {
        internal RtpPacketEventArgs()
        {
        }

        internal RtpPacketEventArgs(MediaTrack track, RtpFormat format, byte[] buffer, int count, DateTime arrival) => Set(track, format, buffer, count, arrival);

        internal RtpPacketEventArgs Set(MediaTrack track, RtpFormat format, byte[] buffer, int count, DateTime arrival)
        {
            Track = track;
            Format = format;
            Buffer = buffer;
            Count = count;
            Arrival = arrival;
            var span = new ReadOnlySpan<byte>(buffer, 0, count);
            Marker = (span[1] & 0x80) != 0;
            PayloadType = span[1] & 0x7F;
            SequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2));
            Timestamp = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4));
            Ssrc = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8));
            // of its CSRCs and extensions, the payload after them; of padding, the payload before it (RFC 3550 5.1)
            int offset = 12 + 4 * (span[0] & 0x0F);
            if ((span[0] & 0x10) != 0 && span.Length >= offset + 4)
                offset += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset + 2));
            int end = (span[0] & 0x20) != 0 ? count - span[count - 1] : count;
            PayloadOffset = Math.Min(offset, count);
            PayloadCount = Math.Max(0, end - PayloadOffset);
            return this;
        }

        public MediaTrack Track { get; private set; }
        public RtpFormat Format { get; private set; }
        public byte[] Buffer { get; private set; }
        public int Offset => 0;
        public int Count { get; private set; }
        public DateTime Arrival { get; private set; }
        public bool Marker { get; private set; }
        public int PayloadType { get; private set; }
        public ushort SequenceNumber { get; private set; }
        public uint Timestamp { get; private set; }
        public uint Ssrc { get; private set; }

        /// <summary>Of simulcast received, the RID of the layer it is of (RFC 8853); else null.</summary>
        public string Rid { get; internal set; }

        /// <summary>Of audio of the audio level negotiated, its level (RFC 6464): of -dBov, of 0, the loudest, to 127; else null.</summary>
        public int? AudioLevel { get; internal set; }

        /// <summary>Of audio of the audio level negotiated, whether the sender found voice in it; else null.</summary>
        public bool? VoiceActivity { get; internal set; }

        /// <summary>Of video of its orientation negotiated, the rotation it is to be shown of, of degrees clockwise; else null.</summary>
        public int? VideoRotation { get; internal set; }

        /// <summary>Where its payload begins in the buffer: after its header, its CSRCs and its header extensions.</summary>
        public int PayloadOffset { get; private set; }

        /// <summary>The bytes of its payload, its padding not of them.</summary>
        public int PayloadCount { get; private set; }
    }

    /// <summary>
    /// A compound RTCP packet received, its SRTCP undone: its sender reports, and its report blocks - of a sender, what the
    /// peer says of how its packets arrive. It, its buffer, its lists and their reports are the connection's own again once
    /// the event returns, of the next packet: what is kept of them is to be copied.
    /// </summary>
    public sealed class RtcpPacketEventArgs : EventArgs
    {
        internal readonly List<SenderReport> _senderReports = new List<SenderReport>();
        internal readonly List<(uint Reporter, ReportBlock Block)> _reportBlocks = new List<(uint Reporter, ReportBlock Block)>();

        internal RtcpPacketEventArgs()
        {
        }

        internal RtcpPacketEventArgs Set(byte[] buffer, int count, DateTime arrival)
        {
            Buffer = buffer;
            Count = count;
            Arrival = arrival;
            return this;
        }

        public byte[] Buffer { get; private set; }
        public int Offset => 0;
        public int Count { get; private set; }
        public IReadOnlyList<SenderReport> SenderReports => _senderReports;

        /// <summary>The report blocks of its receiver and sender reports, each of the source it reports - of a sender, its own.</summary>
        public IReadOnlyList<(uint Reporter, ReportBlock Block)> ReportBlocks => _reportBlocks;
        public DateTime Arrival { get; private set; }
    }

    /// <summary>
    /// A certificate of DTLS for any number of connections, as RTCCertificate is: generated once and given to each in
    /// <see cref="PeerConnectionOptions.Certificate"/>, the cost of its key paid once rather than of each connection. Its
    /// fingerprint is then of all of them alike, as a browser's are of one origin.
    /// </summary>
    public sealed class PeerConnectionCertificate
    {
        internal SharpDTLS.TransportCertificate Certificate { get; }

        /// <summary>The SHA-256 fingerprint of it, as <see cref="PeerConnection.LocalFingerprint"/> has it.</summary>
        public string Fingerprint { get; }

        /// <summary>When it is no longer valid: a connection set up after then is not.</summary>
        public DateTime Expires { get; }

        private PeerConnectionCertificate(SharpDTLS.TransportCertificate certificate, DateTime expires)
        {
            Certificate = certificate;
            Fingerprint = DtlsCertificateUtils.Fingerprint(certificate.Certificate);
            Expires = expires;
        }

        /// <summary>A new one of ECDSA P-256, as each connection makes without one: valid for <paramref name="validity"/>, 30 days by default.</summary>
        public static PeerConnectionCertificate Generate(TimeSpan? validity = null)
        {
            DateTime expires = DateTime.UtcNow + (validity ?? TimeSpan.FromDays(30));
            return new PeerConnectionCertificate(DtlsCertificateUtils.GenerateECDSACertificate("WebRTC", DateTime.UtcNow.AddDays(-1), expires), expires);
        }
    }

    public sealed class PeerConnectionOptions
    {
        /// <summary>
        /// The certificate of DTLS of the connection, of others too; of none, the default, the connection makes its own.
        /// </summary>
        public PeerConnectionCertificate Certificate { get; set; }

        /// <summary>The video codecs whose formats an answer takes, of the names of their rtpmap.</summary>
        public static readonly string[] DefaultVideoCodecs = { "H264", "H265", "AV1", "VP9", "VP8" };

        /// <summary>The audio codecs whose formats an answer takes.</summary>
        public static readonly string[] DefaultAudioCodecs = { "opus", "PCMU", "PCMA", "G722" };

        /// <summary>The ICE agent's options: its STUN servers, its addresses. Its role is the answerer's - see the remarks of PeerConnection.</summary>
        public IceAgentOptions Ice { get; set; } = new IceAgentOptions();

        /// <summary>
        /// Of <see cref="PeerConnection.SendFrame(MediaTrack, ReadOnlySpan{byte}, uint, int)"/>, the packetizers of codecs, of
        /// their encoding names of any case, each made of the format it sends: at first those of SharpRTP's
        /// <see cref="RTPPayloadFormats.Packetizers"/> - H264, H265, H266, AV1, VP9 and VP8, opus, PCMU, PCMA and G722 a frame
        /// a packet, and the others it has. One set adds a codec, or replaces the one of its name; one removed sends no frames
        /// of it. Of those set before the connection sends.
        /// </summary>
        public IDictionary<string, Func<RtpFormat, IRTPPacketizer>> Packetizers { get; } = FramePacketizers.CreatePacketizers();

        /// <summary>
        /// Of <see cref="PeerConnection.FrameReceived"/>, the depacketizers of codecs, of their encoding names of any case, each
        /// made of the format it receives, one a source: at first those of SharpRTP's <see cref="RTPPayloadFormats.Depacketizers"/>,
        /// of the codecs of <see cref="Packetizers"/>. One set adds a codec, or replaces the one of its name; one removed raises
        /// no frames of it. Of those set before the connection receives. A depacketizer that is an
        /// <see cref="IRTPHeaderExtensionReader"/> is given each packet's header extension before its payload.
        /// </summary>
        public IDictionary<string, Func<RtpFormat, IRTPDepacketizer>> Depacketizers { get; } = FramePacketizers.CreateDepacketizers();

        public PeerConnectionOptions()
        {
            AcceptFormat = (kind, format) =>
                (kind == "video" ? DefaultVideoCodecs.Contains(format.Name, StringComparer.OrdinalIgnoreCase)
                : kind == "audio" && DefaultAudioCodecs.Contains(format.Name, StringComparer.OrdinalIgnoreCase))
                || (format.Name != null && Depacketizers.ContainsKey(format.Name));
        }

        /// <summary>
        /// Whether the answer takes a format of the offer: of the kind - "audio", "video" - and the format. Of the default, a
        /// format of <see cref="DefaultVideoCodecs"/> of video, of <see cref="DefaultAudioCodecs"/> of audio, or of any kind a
        /// format of a codec of <see cref="Depacketizers"/> - as they are when the offer is answered: one added there is taken.
        /// </summary>
        public Func<string, RtpFormat, bool> AcceptFormat { get; set; }

        /// <summary>
        /// How often RTCP reports are sent: of the tracks that send, a sender report of each (RFC 3550 6.4.1); else a receiver
        /// report, which keeps the sender from timing the session out.
        /// </summary>
        public TimeSpan ReportInterval { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The packets of each track that sends kept as they went, to send again of the peer's NACK (RFC 4585 6.2.1); of 0,
        /// none: a NACK is not answered.
        /// </summary>
        public int RetransmissionHistory { get; set; } = 512;

        /// <summary>
        /// The packets of each track sent again at most each second, of all the NACKs: of a peer that asks of more, the rest are
        /// not sent, as a NACK of a few bytes is to cost no more than a lossy path does.
        /// </summary>
        public int MaxRetransmissionsPerSecond { get; set; } = 200;

        /// <summary>
        /// The estimate of what the path takes, of bits each second, before the peer's transport-wide feedback has told of it
        /// (draft-ietf-rmcat-gcc-02): see <see cref="PeerConnection.EstimatedBitrate"/>.
        /// </summary>
        public long StartBitrate { get; set; } = 600_000;

        /// <summary>The least the estimate falls to, of bits each second.</summary>
        public long MinBitrate { get; set; } = 30_000;

        /// <summary>The most the estimate grows to, of bits each second.</summary>
        public long MaxBitrate { get; set; } = 10_000_000;

        /// <summary>
        /// Whether the packets of video are paced: sent at 2.5 times the estimate, rather than a frame at once, of a track of
        /// the transport-wide sequence number negotiated. Of a pace too slow for what is sent, a queue of up to 2048 packets
        /// builds, and what comes past it goes at once.
        /// </summary>
        public bool Pacing { get; set; } = true;

        /// <summary>
        /// Of a source of a rate of its own - a camera's stream forwarded, of no encoder to follow the estimate - the packets of
        /// video paced no slower than they come (of the pacing's 2.5 times), rather than held for an estimate below it, which of
        /// such a source only delays them, up to 2 s. False by default: of an encoder that follows the estimate, a fall of it is
        /// kept to at once rather than once the encoder follows.
        /// </summary>
        public bool PaceAtSourceRate { get; set; }

        /// <summary>
        /// Whether transport-wide congestion control is negotiated - its header extension and "transport-cc" feedback
        /// (draft-holmer-rmcat-transport-wide-cc-extensions-01) - of what <see cref="PeerConnection.EstimatedBitrate"/> is
        /// estimated of. True by default. Of false, neither offered nor answered: of a sender of nothing to adapt - one
        /// stream forwarded - the peer's feedback of 20 packets a second, and the 4 bytes of each packet sent, for nothing.
        /// The estimate is then of the peer's REMB alone, of abs-send-time, if it sends any.
        /// </summary>
        public bool TransportFeedback { get; set; } = true;

        /// <summary>
        /// Of more than zero, the packets of each source received are handed up in the order of their sequence numbers: one
        /// after a gap held until the gap is filled - of the retransmission a NACK asks for - or for this long at most, when
        /// the gap is given up on; one older than what was handed up, or one twice, dropped. Of zero, the default, each as it
        /// comes.
        /// </summary>
        public TimeSpan ReorderDelay { get; set; } = TimeSpan.Zero;

        /// <summary>What it does, a line at a time, of anything given: of its ICE agent too, of none given it.</summary>
        public Action<string> Trace { get; set; }
    }

    /// <summary>
    /// A WebRTC peer connection (RFC 8829, 8834, 8835) of either side: one that answers an offer to receive - of the media the
    /// offer sends, those of formats it takes - or one that offers to send, as a server of media does - of the tracks added to
    /// it. One ICE transport for all of them - BUNDLE (RFC 9143) and rtcp-mux (RFC 5761) - as WebRTC has it; its keys of
    /// DTLS-SRTP (RFC 5764) of a handshake whose peer certificate is the one the peer's fingerprint is of (RFC 8122).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first offer and answer fix the roles. Answering: the ICE agent is controlled, unless the offerer is ICE lite; lite
    /// itself, of its options, the answer says so; its DTLS role the client's, "active", unless the offer says it is the active
    /// one itself. Offering: the ICE agent controlling, unless lite; DTLS "actpass", its role the one the answer leaves it.
    /// </para>
    /// <para>
    /// After it, either side offers again - <see cref="CreateOfferAsync"/> and <see cref="SetAnswer"/> - or answers -
    /// <see cref="CreateAnswerAsync"/> - one negotiation at a time (<see cref="SignalingState"/>): tracks added, stopped, or of
    /// another direction (<see cref="NegotiationNeeded"/>, <see cref="TrackAdded"/>), each media description in its place, ICE
    /// and the DTLS association as they were; of an offer of new ICE credentials, ICE restarts (RFC 8445 9).
    /// </para>
    /// <para>
    /// RTP and RTCP are handed up as they come, their SRTP undone, each packet of its track; reports go once a second - a
    /// sender report of each track that sent, else a receiver report - and a Picture Loss Indication of
    /// <see cref="RequestKeyFrame"/>. <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/> sends a payload
    /// of a track, of an RTP header of its source, protected by SRTP; a NACK is answered of the packets kept, and a Picture Loss
    /// Indication or a Full Intra Request is <see cref="KeyFrameRequested"/>.
    /// </para>
    /// The peer's end-of-candidates - of its description, or trickled - is the agent's, of either side.
    /// </remarks>
    public sealed class PeerConnection : IDisposable
    {
        private readonly PeerConnectionOptions _options;
        private readonly object _sync = new object();
        private readonly SharpDTLS.TransportCertificate _certificate;
        // of each RTP packet, its track: of the descriptions last negotiated, swapped whole of each new one
        private volatile RtpDemux _demux = RtpDemux.Empty;
        private readonly Dictionary<uint, ReceptionStatistics> _statistics = new Dictionary<uint, ReceptionStatistics>();
        // of each source received, its counts for the stats; of _sync held
        private readonly Dictionary<uint, InboundCounters> _inbound = new Dictionary<uint, InboundCounters>();
        // of each source received of video of NACK negotiated, what it is missing; of _sync held
        private readonly Dictionary<uint, NackGenerator> _nacks = new Dictionary<uint, NackGenerator>();
        // of a reorder delay, of each source received, its packets in order: of _sync held; and all of them, for the timer
        private readonly Dictionary<uint, ReorderBuffer> _reorders = new Dictionary<uint, ReorderBuffer>();
        private volatile ReorderBuffer[] _reorderList = Array.Empty<ReorderBuffer>();
        private Timer _reorderTimer;
        private Action<MediaTrack, byte[], int, DateTime> _deliver;
        // of each source received of ULPFEC negotiated, its media packets kept for what FEC recovers; of audio of RED, the
        // last sequence number of each source, of what its redundancy recovers; of _sync held
        private readonly Dictionary<uint, UlpfecReceiver> _fecs = new Dictionary<uint, UlpfecReceiver>();
        private readonly Dictionary<uint, ushort> _redLast = new Dictionary<uint, ushort>();
        // of the tests and the browser check: the packets of RED received, those recovered of FEC and of RED's redundancy
        internal int _redReceived;
        internal int _fecReceived;
        internal int _fecRecovered;
        internal int _redRecovered;

        // of the browser check: of a report's delay, of a round trip the peer finds longer, its FEC, as of a path of 150 ms;
        // of no NACKs, the losses the reports tell of, that its FEC is of
        internal TimeSpan ReportDelay { get; set; }
        internal bool Nacking { get; set; } = true;
        private readonly List<MediaTrack> _tracks = new List<MediaTrack>();
        // the peer's candidates trickled before its offer was answered
        private readonly List<string> _pendingCandidates = new List<string>();
        private const int MaxPendingCandidates = 100;
        private const int MaxCandidateLength = 1024;
        // of an offer: what a conference of many tracks has, far from what makes answering it cost seconds and megabytes
        private const int MaxMediaDescriptions = 256;
        private readonly uint _ssrc;
        private readonly string _cname;
        private readonly string _sessionId = ((ulong)DateTime.UtcNow.Ticks & 0x7FFFFFFFFFFFFFFF).ToString(CultureInfo.InvariantCulture);
        private readonly string _streamId = Guid.NewGuid().ToString("N");
        private int _sessionVersion = 2;

        private IceAgent _agent;
        private IceDatagramTransport _dtls;
        // of the peer's first flight, come before the pair was selected here: up to two handshake datagrams, for the DTLS of it
        private List<byte[]> _earlyDtls;
        private IDtlsTransport _dtlsTransport;
        // of the handshake done: what comes of DTLS read as it comes, on the thread it comes of (DrainDtls), not of a thread
        // waiting on each connection
        private volatile bool _dtlsUp;
        private byte[] _dtlsBuffer;
        // of DrainDtls: the calls made of it, of one reading at a time and none missed
        private int _dtlsDrains;
        private ISrtpContext _srtp;
        // the connection's own, taken while a packet is handled and given back after: not of each thread, as the agent's
        // receiving loops go from one thread of the pool to another; a second loop at once makes its own
        private RtpPacketEventArgs _rtpPacket;

        // of SendFrame, the packetizer of each track, layer and payload type, of the codec it was made of; of FrameReceived,
        // the frames of each source
        private readonly ConcurrentDictionary<(MediaTrack Track, string Rid, int PayloadType), FrameWriter> _packetizers =
            new ConcurrentDictionary<(MediaTrack, string, int), FrameWriter>();
        private readonly ConcurrentDictionary<uint, FrameSource> _frameSources = new ConcurrentDictionary<uint, FrameSource>();
        private static readonly long KeyFrameRequestInterval = System.Diagnostics.Stopwatch.Frequency / 10;

        /// <summary>The largest payload of a packet a packetizer is to make: <see cref="IRTPPayloadWriter.MaxPayload"/>.</summary>
        internal const int MaxFramePayload = 1100;

        // of a track, a layer and a payload type, its packetizer, of the codec it was made of, and where its payloads go: of a
        //  payload in parts - a payload format's header, then the frame's data - each copied straight into the packet
        private sealed class FrameWriter : IRTPPayloadPartsWriter
        {
            private readonly PeerConnection _connection;
            private readonly MediaTrack _track;
            private readonly string _rid;
            private readonly int _payloadType;

            internal FrameWriter(PeerConnection connection, MediaTrack track, string rid, int payloadType, string codec, IRTPPacketizer packetizer)
            {
                (_connection, _track, _rid, _payloadType) = (connection, track, rid, payloadType);
                (Codec, Packetizer) = (codec, packetizer);
            }

            internal string Codec { get; }
            internal IRTPPacketizer Packetizer { get; }

            public int MaxPayload => MaxFramePayload;

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker) =>
                Write(payload, ReadOnlySpan<byte>.Empty, timestamp, marker);

            public bool Write(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker) =>
                _connection.SendParts(_track, _rid, header, data, timestamp, marker, _payloadType);
        }

        // of a source, its depacketizer, of the payload type it was made of, and where its frames go: of the packet being
        // depacketized, of its handler
        private sealed class FrameSource : IRTPFrameSink
        {
            private readonly PeerConnection _connection;
            private readonly EncodedFrameEventArgs _frame = new EncodedFrameEventArgs();
            private long _keyFrameRequested = long.MinValue / 2;

            internal FrameSource(PeerConnection connection) => _connection = connection;

            internal int PayloadType;
            internal IRTPDepacketizer Depacketizer;
            internal RtpPacketEventArgs Packet;
            internal EventHandler<EncodedFrameEventArgs> Handler;

            public void Frame(byte[] buffer, int offset, int count, uint timestamp)
            {
                if (buffer == null)
                    throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset > buffer.Length - count)
                    throw new ArgumentOutOfRangeException(nameof(count));
                Handler?.Invoke(_connection, _frame.Set(Packet, buffer, offset, count, timestamp));
            }

            public void Lost()
            {
                if (Packet?.Track.Kind != "video")
                    return;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now - _keyFrameRequested < KeyFrameRequestInterval)
                    return;
                _keyFrameRequested = now;
                _connection.RequestKeyFrame(Packet.Track);
            }
        }
        private byte[] _relayed;
        private RtcpPacketEventArgs _rtcpPacket;
        private bool _isDtlsClient;
        private string _remoteFingerprintAlgorithm;
        private string _remoteFingerprint;
        // of the handshake begun: once, of the pair selected
        private bool _dtlsStarted;
        private Timer _reportTimer;
        // of congestion control: the peer's packets' arrivals told of, the estimate of the peer's feedback, the pace of video
        private readonly TransportFeedback _arrivals = new TransportFeedback();
        private readonly BandwidthEstimator _estimator;
        private Pacer _pacer;
        // of the first RTP packet received: of a connection that only sends, nothing of 20 a second to tell of
        private Timer _feedbackTimer;
        private bool _feedbackStopped;
        private const int FeedbackIntervalMilliseconds = 50;
        private const double PacingFactor = 2.5;
        private volatile bool _closed;
        private int _unprotectFailures;
        // the data channels' SCTP association over DTLS (RFC 8261), of the first channel created or offered
        private SctpAssociation _sctp;
        private DataChannelTransport _channels;
        // of a packet of SCTP in a DTLS record of a datagram of IceDatagramTransport.Mtu
        private const int SctpPacketSize = IceDatagramTransport.Mtu - 100;
        private const string DataChannelFormat = "webrtc-datachannel";
        // this side's SCTP port, SctpAssociationOptions.LocalPort's, as browsers have it
        private const string SctpPort = "5000";

        public PeerConnection(PeerConnectionOptions options = null)
        {
            _options = options ?? new PeerConnectionOptions();
            _estimator = new BandwidthEstimator(_options.StartBitrate, _options.MinBitrate, _options.MaxBitrate);
            var certificate = _options.Certificate ?? PeerConnectionCertificate.Generate();
            _certificate = certificate.Certificate;
            LocalFingerprint = certificate.Fingerprint;

            byte[] random = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(random);
            _ssrc = BitConverter.ToUInt32(random, 0);
            _cname = Convert.ToBase64String(random, 4, 12);
        }

        /// <summary>The SHA-256 fingerprint of its certificate, as the answer has it: "AB:CD:...".</summary>
        public string LocalFingerprint { get; }

        public PeerConnectionState State { get; private set; } = PeerConnectionState.New;

        /// <summary>
        /// What the path to the peer takes, of bits each second, as the peer's transport-wide feedback tells of the packets
        /// sent (draft-ietf-rmcat-gcc-02): of the delay it builds, and of the losses. What the encoders are to send of, all
        /// tracks together; of no feedback, <see cref="PeerConnectionOptions.StartBitrate"/>.
        /// </summary>
        public long EstimatedBitrate => _estimator.Estimate;

        /// <summary>The round trip of the peer's last report of a source sent, null of none yet: as of <see cref="GetStats"/>, of no stats made.</summary>
        public TimeSpan? RoundTripTime { get { long ticks = Interlocked.Read(ref _roundTripTicks); return ticks > 0 ? TimeSpan.FromTicks(ticks) : (TimeSpan?)null; } }

        private long _roundTripTicks;

        /// <summary>The packets of video the pacer holds: as of <see cref="GetStats"/>, of no stats made.</summary>
        public int PacedPackets => _pacer?.Queued ?? 0;

        /// <summary>
        /// The estimate changed, of 5% or more: of bits each second, raised on the thread of the feedback. Of a peer's REMB
        /// (draft-alvestrand-rmcat-remb-03), the estimate is held below what it asks for - and of a peer of no transport-wide
        /// feedback, is it.
        /// </summary>
        public event EventHandler<long> BitrateEstimateChanged;

        public SessionDescription RemoteDescription { get; private set; }

        public SessionDescription LocalDescription { get; private set; }

        /// <summary>
        /// The tracks: those negotiated, in the order of their media descriptions - those stopped too - then those added and
        /// not negotiated yet.
        /// </summary>
        public IReadOnlyList<MediaTrack> Tracks { get { lock (_sync) return _tracks.ToList(); } }

        /// <summary>Its ICE agent, once the offer is answered.</summary>
        public IceAgent IceAgent => _agent;

        public event EventHandler<PeerConnectionState> StateChanged;

        /// <summary>A local candidate, as it is gathered: to be trickled to the peer, if the signalling does.</summary>
        public event EventHandler<IceCandidate> LocalCandidate;

        public event EventHandler<RtpPacketEventArgs> RtpPacketReceived;

        /// <summary>
        /// An encoded frame received whole, of the packets of a source, of the depacketizer of its codec of
        /// <see cref="PeerConnectionOptions.Depacketizers"/>; of a codec of none, no frames. A frame of a packet lost is
        /// dropped, and of a video track a key frame asked for (<see cref="RequestKeyFrame"/>), at most once a source in 100
        /// ms. Of VP8, VP9 and AV1, the frames before the first key frame - of a source joined in the middle - are dropped
        /// too, as lost; of H.264, H.265 and H.266, one that cannot be decoded for want of what came before it is the
        /// receiver's to ask a key frame for.
        /// </summary>
        public event EventHandler<EncodedFrameEventArgs> FrameReceived;

        public event EventHandler<RtcpPacketEventArgs> RtcpPacketReceived;

        /// <summary>A track that sends is asked for a key frame: of the peer's Picture Loss Indication (RFC 4585 6.3.1) or Full Intra Request (RFC 5104 4.3.1).</summary>
        public event EventHandler<MediaTrack> KeyFrameRequested;

        /// <summary>A data channel the peer opened.</summary>
        public event EventHandler<DataChannelEventArgs> DataChannelReceived;

        /// <summary>
        /// A data channel (RFC 8831): offered of an "application" media description of its own, of the first one; it opens
        /// once DTLS and SCTP are up. Of one created once negotiated, a negotiation is needed of none negotiated yet.
        /// </summary>
        public DataChannel CreateDataChannel(string label, DataChannelOptions options = null)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            DataChannel channel;
            bool needed;
            lock (_sync)
            {
                channel = DataChannels().CreateDataChannel(label, options);
                needed = !_lines.Any(l => l.IsData);
            }
            if (needed)
                NeedNegotiation();
            return channel;
        }

        // the data channels, made of the first; of _sync held
        private DataChannelTransport DataChannels()
        {
            if (_channels == null)
            {
                _sctp = new SctpAssociation(new SctpAssociationOptions { MaxPacketSize = SctpPacketSize, MessageInterleaving = true, ZeroChecksum = true, Log = m => Trace("SCTP: " + m) }, (buffer, offset, count) =>
                {
                    try
                    {
                        _dtlsTransport?.Send(buffer, offset, count);
                    }
                    catch (Exception ex)
                    {
                        Trace($"SCTP not sent: {ex.Message}");
                    }
                });
                _channels = new DataChannelTransport(_sctp, _isDtlsClient);
                _channels.DataChannelReceived += (s, e) => DataChannelReceived?.Invoke(this, e);
            }
            return _channels;
        }

        // of a data channel media description negotiated and DTLS up: SCTP connects, of both sides (RFC 8841 9.3)
        private void ConnectSctp()
        {
            lock (_sync)
            {
                if (_sctp == null || _dtlsTransport == null || !_lines.Any(l => l.IsData))
                    return;
            }
            _sctp.ConnectAsync().ContinueWith(t => Trace($"SCTP not connected: {t.Exception.InnerException?.Message}"), TaskContinuationOptions.OnlyOnFaulted);
        }

        // of the peer's data channel media description: its SCTP port (RFC 8841 5.2, or of "a=sctpmap" of the drafts before
        // it), 5000 of none given, set until SCTP connects; the largest message it takes (RFC 8841 6), 64 KiB of none given. Of
        // _sync held
        private void SetRemoteSctp(MediaDescription media)
        {
            var channels = DataChannels();
            if (ushort.TryParse(media.GetAttribute("sctp-port") ?? SctpMapPort(media), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port)
                && port != 0 && _sctp.State == SctpState.Closed)
                _sctp.RemotePort = port;
            if (long.TryParse(media.GetAttribute("max-message-size"), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                channels.MaxMessageSize = size;
        }

        // of a data channel media description of the drafts before RFC 8841 - "m=application 9 DTLS/SCTP 5000" and
        // "a=sctpmap:5000 webrtc-datachannel 1024" - its port, of its format; else null
        private static string SctpMapPort(MediaDescription media)
        {
            foreach (string map in media.GetAttributes("sctpmap"))
            {
                string[] parts = map.Split(' ');
                if (parts.Length >= 2 && parts[1] == DataChannelFormat && media.FormatIds.Contains(parts[0]))
                    return parts[0];
            }
            return null;
        }

        private void Trace(string message) => _options.Trace?.Invoke(message);

        #region Offer and answer

        // a media description of the session, as the last negotiation left it: of a track, or rejected - of the peer's media
        // this side took none of, or of a track stopped - its place kept in every offer after (RFC 8829 5.2.2)
        private sealed class MediaLine
        {
            public string Kind;
            public string Protocol;
            public string Mid;
            public IReadOnlyList<string> FormatIds;
            public MediaTrack Track;
            // of the data channels, negotiated or offered: of no track
            public bool IsData;
        }

        // the header extensions negotiated, of their IDs, kept in the offers after (RFC 8285 6); of _sync held
        private readonly Dictionary<string, int> _extensionIds = new Dictionary<string, int>();

        // of a media description negotiated of a track - the peer's offer, or its answer - its extensions, of what the track's
        // packets carry; of _sync held
        private void Negotiated(MediaTrack track, MediaDescription media)
        {
            bool transportSequence = _options.TransportFeedback;
            foreach (var (id, uri) in RtpExtensions.Answered(media, transportSequence))
                _extensionIds[uri] = id;
            track.Extensions = RtpExtensions.Of(media, track.Mid, transportSequence: transportSequence);
            // of simulcast sent: the layers the peer's description takes (RFC 8853 5.3), of "a=simulcast:recv"; of none, the
            // first alone, as one stream
            if (track.SendLayers.Length > 0)
            {
                var taken = SimulcastOf(media, "recv");
                for (int i = 0; i < track.SendLayers.Length; i++)
                {
                    var layer = track.SendLayers[i];
                    layer.Extensions = RtpExtensions.Of(media, track.Mid, taken.Count > 0 ? layer.Rid : null, transportSequence: transportSequence);
                    layer.RtxExtensions = RtpExtensions.Of(media, track.Mid, taken.Count > 0 ? layer.Rid : null, repaired: true, transportSequence: transportSequence);
                    layer.Active = taken.Count > 0 ? taken.Contains(layer.Rid) : i == 0;
                }
            }
        }

        // the media descriptions of the session, of the last negotiation; of the offer under way, those it offers
        private List<MediaLine> _lines = new List<MediaLine>();
        private List<MediaLine> _offeredLines;
        // one negotiation at a time: of a second begun while one is, an InvalidOperationException
        private int _negotiating;
        // of a change of the tracks since the last offer, to be told of as NegotiationNeeded once stable
        private bool _negotiationNeeded;
        // of the offer under way: the local description before it, and whether a negotiation was needed then
        private SessionDescription _stableLocalDescription;
        private bool _neededAtOffer;

        /// <summary>Where its offer and answer are (RFC 8829 3.2): stable of none under way.</summary>
        public SignalingState SignalingState { get; private set; } = SignalingState.Stable;

        /// <summary>
        /// A change of the tracks the peer is to be told of, of a new offer: a track added, its direction changed, or stopped.
        /// Of once the first offer and answer are done, and when stable: of a change while an offer is under way, once it is
        /// answered. Raised on a thread of the pool, after the call that made the change.
        /// </summary>
        public event EventHandler NegotiationNeeded;

        /// <summary>A track that receives now, and did not: of an offer or an answer of the peer's, before the call returns.</summary>
        public event EventHandler<MediaTrack> TrackAdded;

        private void BeginNegotiation()
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            if (Interlocked.Exchange(ref _negotiating, 1) == 1)
                throw new InvalidOperationException("An offer or an answer is under way.");
        }

        private void EndNegotiation() => Volatile.Write(ref _negotiating, 0);

        /// <summary>
        /// Answers an offer. Of each of its media descriptions, a track: the one negotiated of its mid; else the first track
        /// added and not negotiated of its kind, of a format of the offer's and a direction left; else, of one the offer sends,
        /// one made of it that receives, of the formats the options accept. What it takes none of, it rejects (RFC 8829 5.3.1:
        /// a port of 0). The first gathers the candidates - in the answer itself, and told of as <see cref="LocalCandidate"/>
        /// too - and begins ICE with the offer's candidates. A later one, of either side, may add media descriptions, stop
        /// some - of a port of 0 - and change their directions and formats; of new ICE credentials, ICE restarts, and the
        /// answer is of the agent's new ones.
        /// </summary>
        /// <exception cref="InvalidOperationException">Of an offer of its own under way: glare, of which one side rolls back.</exception>
        /// <exception cref="NotSupportedException">
        /// Of a first offer of none of the media accepted; of an offer of ICE lite to a lite answerer; or of a later offer that
        /// reorders or drops the media descriptions negotiated, of another fingerprint, or that turns the DTLS roles, which
        /// would be a new DTLS association. Of any of them, nothing of the connection changed.
        /// </exception>
        public async Task<string> CreateAnswerAsync(string offer, CancellationToken cancellationToken = default)
        {
            BeginNegotiation();
            List<MediaTrack> added;
            string result;
            try
            {
                if (SignalingState != SignalingState.Stable)
                    throw new InvalidOperationException("It has an offer of its own under way: of glare, the polite side rolls back (Rollback) and answers; the peer's answer is of SetAnswer.");

                var remote = SessionDescription.Parse(offer);
                if (remote.Media.Count > MaxMediaDescriptions)
                    throw new NotSupportedException($"The offer is of more than {MaxMediaDescriptions} media descriptions.");
                var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new ArgumentException("The offer has no media.", nameof(offer));
                var (ufrag, password, fingerprint) = ReadTransport(remote, transport, "offer", nameof(offer));
                bool remoteLite = remote.HasAttribute("ice-lite");
                bool first = _agent == null;
                string setup = remote.GetAttribute(transport, "setup") ?? "actpass";

                List<Answered> answered;
                IReadOnlyList<IceCandidate> candidates;
                if (first)
                {
                    SetRemoteFingerprint(fingerprint);
                    // RFC 8842 5.3: "active" of the offer leaves the answerer passive, the DTLS server; else - "actpass",
                    // "passive" - the answerer is the client
                    _isDtlsClient = setup != "active";
                    if (_channels != null)
                        _channels.IsDtlsClient = _isDtlsClient;

                    // RFC 8445 6.1.1: of a lite peer, the full agent controls; of two lite ones, neither would check
                    if (remoteLite && _options.Ice.Lite)
                        throw new NotSupportedException("The offerer is ICE lite, and so is this answerer: neither would check a pair.");
                    _options.Ice.Role = IceRole.Controlled;
                    CreateAgent();
                    _agent.SetRemoteLite(remoteLite);

                    lock (_sync)
                    {
                        answered = Match(remote, _tracks.ToList());
                        if (answered.All(a => a == null))
                            throw new NotSupportedException("The offer is of none of the media of the formats accepted, nor of the tracks added.");
                        SignalingState = SignalingState.HaveRemoteOffer;
                        added = Commit(remote, answered, first: true);
                    }
                    try
                    {
                        candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_sync)
                            SignalingState = SignalingState.Stable;
                    }
                }
                else
                {
                    CheckFingerprint(fingerprint, "offer");
                    // the DTLS association as it is: of "actpass", the roles kept; of the role this side has, a new one
                    if ((setup == "active" && _isDtlsClient) || (setup == "passive" && !_isDtlsClient))
                        throw new NotSupportedException("The offer turns the DTLS roles: a new DTLS association is not done.");
                    if (remoteLite && _agent.IsLite)
                        throw new NotSupportedException("The offerer is ICE lite, and so is this answerer: neither would check a pair.");

                    lock (_sync)
                    {
                        CheckLines(remote);
                        answered = Match(remote, _tracks.ToList());
                        added = Commit(remote, answered, first: false);
                    }
                    _agent.SetRemoteLite(remoteLite);
                    if (_agent.SetRemoteCredentials(ufrag, password))
                        Trace("ICE restart of the offer");
                    AddRemoteCandidates(remote);
                    _sessionVersion++;
                    candidates = _agent.LocalCandidates;
                }

                RemoteDescription = remote;
                LocalDescription = WriteDescription(AnswerSections(remote, answered), candidates, remote.HasAttribute("extmap-allow-mixed"));
                if (first)
                    Begin(remote, ufrag, password);
                result = LocalDescription.ToString();
            }
            finally
            {
                EndNegotiation();
            }
            // of the negotiation done: a handler may offer, or answer, of its own
            Negotiated(added);
            return result;
        }

        // the ICE credentials and the fingerprint of a description, of its first media description that is not rejected
        private static (string Ufrag, string Password, string Fingerprint) ReadTransport(SessionDescription remote, MediaDescription transport, string what, string parameter)
        {
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException($"The {what} has no ICE credentials, or no fingerprint.", parameter);
            // "<hash> <value>" (RFC 8122 5), checked before anything is changed of it
            int space = fingerprint.IndexOf(' ');
            if (space <= 0 || fingerprint.Substring(space + 1).Trim().Length == 0)
                throw new ArgumentException($"The {what}'s fingerprint is not of a hash and a value.", parameter);
            return (ufrag, password, fingerprint);
        }

        private void SetRemoteFingerprint(string fingerprint)
        {
            int space = fingerprint.IndexOf(' ');
            _remoteFingerprintAlgorithm = fingerprint.Substring(0, space).Trim();
            _remoteFingerprint = fingerprint.Substring(space + 1).Trim().ToUpperInvariant();
        }

        // of a later description: the fingerprint of the DTLS association as it is
        private void CheckFingerprint(string fingerprint, string what)
        {
            int space = fingerprint.IndexOf(' ');
            if (!string.Equals(fingerprint.Substring(space + 1).Trim(), _remoteFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"The {what} is of another fingerprint: a new DTLS association is not done.");
        }

        // of a later offer: each media description negotiated of a track in its place, of its mid and kind; one rejected may
        // be of another (RFC 8829 5.2.2: recycled); new ones after them; no mid twice. Of _sync held
        private void CheckLines(SessionDescription offer)
        {
            if (offer.Media.Count < _lines.Count)
                throw new NotSupportedException("The offer drops media descriptions negotiated: they are kept, of a port of 0 once rejected.");
            for (int i = 0; i < _lines.Count; i++)
            {
                var line = _lines[i];
                var media = offer.Media[i];
                if (((line.Track != null && !line.Track.IsStopped) || line.IsData) && (media.Mid != line.Mid || media.Kind != line.Kind))
                    throw new NotSupportedException($"The offer reorders or changes the media description of mid {line.Mid}.");
            }
            var mids = offer.Media.Where(m => m.Mid != null).Select(m => m.Mid).ToList();
            if (mids.Distinct().Count() != mids.Count)
                throw new NotSupportedException("The offer is of a mid of two media descriptions.");
        }

        // of the first description of the peer: its credentials and candidates, those trickled before it, and ICE begun
        private void Begin(SessionDescription remote, string ufrag, string password)
        {
            _agent.SetRemoteCredentials(ufrag, password);
            AddRemoteCandidates(remote);
            List<string> pending;
            lock (_sync)
            {
                pending = _pendingCandidates.ToList();
                _pendingCandidates.Clear();
            }
            foreach (string candidate in pending)
                _agent.AddRemoteCandidate(candidate);
            _agent.Start();
            SetState(PeerConnectionState.Connecting);
        }

        // of the answer to an offer: of each of its media descriptions, its track - made of it, or one added - of the formats
        // and direction taken; of one negotiated it rejects now, its track stopped; the tracks in the order of the media
        // descriptions, the rest after. The tracks that receive now and did not. Of _sync held
        private List<MediaTrack> Commit(SessionDescription offer, List<Answered> answered, bool first)
        {
            var receiving = new HashSet<MediaTrack>(_tracks.Where(t => t.IsReceiving));
            var lines = new List<MediaLine>();
            for (int i = 0; i < offer.Media.Count; i++)
            {
                var media = offer.Media[i];
                var a = answered[i];
                var previous = i < _lines.Count ? _lines[i] : null;
                MediaTrack track = null;
                if (a != null && a.IsData)
                {
                    SetRemoteSctp(media);
                    lines.Add(new MediaLine { Kind = media.Kind, Protocol = media.Protocol, Mid = media.Mid, FormatIds = media.FormatIds.ToList(), IsData = true });
                    continue;
                }
                if (a != null)
                {
                    if (a.Track == null)
                    {
                        a.Track = new MediaTrack(media.Kind, media.Mid, a.Formats, MediaDirection.RecvOnly, NewSender());
                        Own(a.Track);
                        _tracks.Add(a.Track);
                    }
                    track = a.Track;
                    track.Mid = media.Mid;
                    track.Formats = a.Formats;
                    track.SetRtx(a.Rtx);
                    track.SetFec(a.Fec);
                    track.SetLayers(a.Rids ?? new List<string>());
                    track.CurrentDirection = a.Direction;
                    Negotiated(track, media);
                }
                else if (previous?.Track != null && previous.Mid == media.Mid)
                {
                    // of a port of 0, or of none of its formats now: stopped, of the peer
                    track = previous.Track;
                    if (!track.IsStopped)
                    {
                        Trace($"The offer stops {track.Kind} {track.Mid}");
                        track.IsStopped = true;
                        track.CurrentDirection = MediaDirection.Inactive;
                    }
                }
                lines.Add(new MediaLine { Kind = media.Kind, Protocol = media.Protocol, Mid = media.Mid, FormatIds = media.FormatIds.ToList(), Track = track });
            }

            var ordered = lines.Where(l => l.Track != null).Select(l => l.Track).Distinct().ToList();
            var rest = _tracks.Where(t => !ordered.Contains(t)).ToList();
            _tracks.Clear();
            _tracks.AddRange(ordered);
            _tracks.AddRange(rest);
            _lines = lines;
            _demux = RtpDemux.Create(Received(answered), first ? null : _demux);
            return _tracks.Where(t => t.IsReceiving && !receiving.Contains(t)).ToList();
        }

        // of a negotiation done: the tracks that receive now told of; of a change since the offer, or of tracks added that no
        // media description took, a negotiation needed
        private void Negotiated(List<MediaTrack> added)
        {
            foreach (var track in added)
                TrackAdded?.Invoke(this, track);
            ConnectSctp();
            bool needed;
            lock (_sync)
            {
                _negotiationNeeded |= _tracks.Any(t => t.Mid == null && !t.IsStopped);
                needed = _negotiationNeeded;
            }
            if (needed)
                RaiseNegotiationNeededLater();
        }

        // of a track of this connection's: its direction changed, or stopped, told of
        private void Own(MediaTrack track)
        {
            track.DirectionChanged = t => NeedNegotiation();
            track.Stopping = OnStopping;
        }

        private void OnStopping(MediaTrack track)
        {
            // its BYE (RFC 3550 6.6), of a source that sent
            for (int i = 0; i < track.SenderCount; i++)
            {
                var sender = track.SenderAt(i);
                if (sender.HasSent)
                    SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = sender.Ssrc }), RTCPUtilities.CreateGoodbye(sender.Ssrc)));
            }
            NeedNegotiation();
        }

        private void NeedNegotiation()
        {
            lock (_sync)
            {
                // before the first offer or answer, it is of that one
                if (_closed || LocalDescription == null)
                    return;
                _negotiationNeeded = true;
            }
            RaiseNegotiationNeededLater();
        }

        private void RaiseNegotiationNeededLater()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_sync)
                {
                    if (!_negotiationNeeded || SignalingState != SignalingState.Stable || _closed)
                        return;
                    _negotiationNeeded = false;
                }
                NegotiationNeeded?.Invoke(this, EventArgs.Empty);
            });
        }

        private void CreateAgent()
        {
            if (_options.Ice.Trace == null && _options.Trace != null)
                _options.Ice.Trace = message => _options.Trace("ICE: " + message);
            _agent = new IceAgent(_options.Ice);
            _agent.CandidateGathered += (s, c) => LocalCandidate?.Invoke(this, c);
            _agent.DataReceived += OnIceData;
            _agent.StateChanged += OnIceStateChanged;
            _agent.SelectedPairChanged += (s, pair) => StartDtls();
        }

        // of a media description of the offer, what the answer takes of it: its track - null of one to be made of it - its
        // formats, of the offer's payload types, and the direction left of the offer's and the track's
        private sealed class Answered
        {
            public MediaDescription Media;
            public MediaTrack Track;
            public List<RtpFormat> Formats;
            public List<RtpFormat> Rtx;
            public List<RtpFormat> Fec;
            public List<string> Rids;
            public MediaDirection Direction;
            // of the data channels: of no track
            public bool IsData;
        }

        /// <summary>
        /// Of each media description of the offer, what the answer takes of it, of null rejected: the track negotiated of its
        /// mid; else the first track added and not negotiated, of its kind, of a format of it and of a direction left; else, of
        /// one the offer sends, a track to be made of it, of the formats the options accept. Of a mid of a track stopped, none.
        /// </summary>
        private List<Answered> Match(SessionDescription offer, IReadOnlyList<MediaTrack> tracks)
        {
            var answered = new List<Answered>();
            var used = new HashSet<MediaTrack>();
            foreach (var media in offer.Media)
            {
                // of the first data channel media description (RFC 8841 5.1)
                if (!IsRejected(media) && media.Kind == "application" && media.Protocol != null && media.Protocol.Contains("SCTP")
                    && (media.FormatIds.Contains(DataChannelFormat) || SctpMapPort(media) != null) && !answered.Any(a => a != null && a.IsData))
                {
                    answered.Add(new Answered { Media = media, IsData = true });
                    continue;
                }
                if (IsRejected(media) || (media.Kind != "audio" && media.Kind != "video") || media.Protocol == null || !media.Protocol.Contains("RTP")
                    || (media.Mid != null && tracks.Any(t => t.IsStopped && t.Mid == media.Mid)))
                {
                    answered.Add(null);
                    continue;
                }
                // of this side, what the offer leaves it: of an offer that sends, to receive
                var offered = Reverse(ParseDirection(media.GetDirection(offer)));
                var formats = media.GetFormats();

                Answered match = null;
                var negotiated = tracks.FirstOrDefault(t => !used.Contains(t) && !t.IsStopped && t.CurrentDirection != null && t.Kind == media.Kind && t.Mid == media.Mid);
                if (negotiated != null)
                {
                    match = Take(negotiated, media, formats, offered);
                }
                else
                {
                    foreach (var added in tracks.Where(t => !used.Contains(t) && !t.IsStopped && t.CurrentDirection == null && t.Mid == null && t.Kind == media.Kind))
                    {
                        match = Take(added, media, formats, offered);
                        if (match != null && match.Direction != MediaDirection.Inactive)
                            break;
                        match = null;
                    }
                    if (match == null && Receives(offered))
                    {
                        var accepted = formats.Where(f => IsCodec(f) && _options.AcceptFormat(media.Kind, f)).ToList();
                        var fec = FecOf(media.Kind, formats, accepted);
                        if (accepted.Count > 0)
                            match = new Answered { Media = media, Formats = accepted, Fec = fec, Rtx = RtxOf(formats, accepted.Concat(fec)), Rids = SimulcastOf(media), Direction = MediaDirection.RecvOnly };
                    }
                }
                if (match?.Track != null)
                    used.Add(match.Track);
                answered.Add(match);
            }
            return answered;
        }

        // of a media description of the peer's of simulcast it sends (RFC 8853 5.2): its RIDs of "a=simulcast:send", each of
        // an "a=rid:<rid> send", the first of each alternative, those paused too; else none
        private static List<string> SimulcastOf(MediaDescription media, string direction = "send")
        {
            string simulcast = media.GetAttribute("simulcast");
            var rids = new List<string>();
            if (simulcast == null)
                return rids;
            string[] parts = simulcast.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int send = Array.IndexOf(parts, direction);
            if (send < 0 || send + 1 >= parts.Length)
                return rids;
            var declared = new HashSet<string>(media.GetAttributes("rid").Select(r => r?.Split(' ')).Where(r => r != null && r.Length >= 2 && r[1] == direction).Select(r => r[0]));
            foreach (string alternatives in parts[send + 1].Split(';'))
            {
                string rid = alternatives.Split(',')[0].TrimStart('~');
                if (rid.Length > 0 && rid.Length <= 16 && declared.Contains(rid) && !rids.Contains(rid) && rids.Count < 8)
                    rids.Add(rid);
            }
            return rids;
        }

        // of a track and a media description of the offer: the offer's formats of the track's - of one the offer made, those
        // the options accept - and the direction left; of no format, null
        private Answered Take(MediaTrack track, MediaDescription media, List<RtpFormat> offered, MediaDirection direction)
        {
            var formats = track.LocalFormats == null
                ? offered.Where(f => IsCodec(f) && _options.AcceptFormat(media.Kind, f)).ToList()
                : offered.Where(f => IsCodec(f) && track.LocalFormats.Any(local => IsSameCodec(local, f))).OrderBy(f => Preference(track.LocalFormats, f)).ToList();
            if (formats.Count == 0)
                return null;
            var answered = Intersect(track.Direction, direction);
            // of FEC, of what it receives
            var fec = Receives(answered) ? FecOf(media.Kind, offered, formats) : new List<RtpFormat>();
            return new Answered { Media = media, Track = track, Formats = formats, Fec = fec, Rtx = RtxOf(offered, formats.Concat(fec)), Rids = Receives(answered) ? SimulcastOf(media) : new List<string>(), Direction = answered };
        }

        // of the name, the clock rate and the channels; of H.264, of the packetization mode too (RFC 6184 8.1), which is
        // another payload format
        // Of H264, the offer's formats of the profile of a local one first, in the local ones' order (a stable sort): the track
        //  sends of the first format answered, and of a browser's Constrained Baseline first in its offer, a camera's High
        //  profile was sent as Constrained Baseline. Of another codec, the offer's order.
        private static int Preference(IReadOnlyList<RtpFormat> local, RtpFormat offered)
        {
            if (!IsNamed(offered, "H264"))
                return 0;
            string profile = H264Profile(offered);
            for (int i = 0; i < local.Count; i++)
            {
                if (IsNamed(local[i], "H264") && H264Profile(local[i]) == profile)
                    return i;
            }
            return local.Count;
        }

        // the profile_idc of "profile-level-id"; of none, Baseline's (RFC 6184 8.1: of none, 420010)
        private static string H264Profile(RtpFormat format)
            => format.GetParameters().TryGetValue("profile-level-id", out string id) && id != null && id.Length >= 2 ? id.Substring(0, 2).ToLowerInvariant() : "42";

        private static bool IsSameCodec(RtpFormat local, RtpFormat offered)
        {
            if (!string.Equals(local.Name, offered.Name, StringComparison.OrdinalIgnoreCase) || local.ClockRate != offered.ClockRate || local.Channels != offered.Channels)
                return false;
            if (!string.Equals(local.Name, "H264", StringComparison.OrdinalIgnoreCase))
                return true;
            return PacketizationMode(local) == PacketizationMode(offered);
        }

        // of an RTX format, the payload type it retransmits of (RFC 4588 8.6); -1 of another format
        internal static int Apt(RtpFormat format)
            => string.Equals(format.Name, "rtx", StringComparison.OrdinalIgnoreCase) && format.GetParameters().TryGetValue("apt", out string apt)
                && int.TryParse(apt, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : -1;

        // of an offer's formats, those of RTX of the formats taken
        private static List<RtpFormat> RtxOf(IEnumerable<RtpFormat> offered, IEnumerable<RtpFormat> taken)
            => offered.Where(f => Apt(f) >= 0 && taken.Any(t => t.PayloadType == Apt(f))).ToList();

        private static bool IsNamed(RtpFormat format, string name) => string.Equals(format.Name, name, StringComparison.OrdinalIgnoreCase);

        // of an offer's formats, those of FEC this side receives of: of video, RED and ULPFEC both; of audio, RED of
        // redundancy of the formats taken alone ("a=fmtp:<pt> 111/111", RFC 2198 5)
        private static List<RtpFormat> FecOf(string kind, IEnumerable<RtpFormat> offered, List<RtpFormat> taken)
        {
            var red = offered.FirstOrDefault(f => IsNamed(f, "red"));
            if (red == null || taken.Count == 0)
                return new List<RtpFormat>();
            if (kind == "video")
            {
                var ulpfec = offered.FirstOrDefault(f => IsNamed(f, "ulpfec"));
                return ulpfec == null ? new List<RtpFormat>() : new List<RtpFormat> { red, ulpfec };
            }
            var blocks = (red.Parameters ?? "").Split('/');
            return blocks.Length > 0 && blocks.All(b => int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out int pt) && taken.Any(t => t.PayloadType == pt))
                ? new List<RtpFormat> { red } : new List<RtpFormat>();
        }

        private static bool IsCodec(RtpFormat format) => Apt(format) < 0 && !IsNamed(format, "red") && !IsNamed(format, "ulpfec");

        private static string PacketizationMode(RtpFormat format) => format.GetParameters().TryGetValue("packetization-mode", out string mode) ? mode : "0";

        // the tracks the answer receives, each of its media description of the offer
        private static IEnumerable<(MediaTrack, MediaDescription)> Received(IEnumerable<Answered> answered)
            => answered.Where(a => a != null && !a.IsData && Receives(a.Direction)).Select(a => (a.Track, a.Media)).ToList();

        // the candidates of an offer, and its end-of-candidates (RFC 8840 4.4), of the session or of a media description
        private void AddRemoteCandidates(SessionDescription remote)
        {
            bool complete = false;
            foreach (var line in remote.Lines.Concat(remote.Media.SelectMany(m => m.Lines)))
            {
                if (line.IsAttribute && line.AttributeName == "candidate")
                    _agent.AddRemoteCandidate(line.AttributeValue);
                else if (line.IsAttribute && line.AttributeName == "end-of-candidates")
                    complete = true;
            }
            if (complete)
                _agent.SetRemoteGatheringComplete();
        }

        /// <summary>
        /// A candidate the peer trickled (RFC 8838): "candidate:..." of its "a=candidate" line; of "end-of-candidates", or of an
        /// empty one - a browser's last - the peer has no more. One that comes before the peer's description - its offer
        /// answered, or its answer set - is kept until it is, as a peer trickles as soon as it gathers.
        /// </summary>
        public bool AddRemoteCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = "end-of-candidates";
            // a candidate line is of a hundred characters or so: one far longer is none
            if (candidate.Length > MaxCandidateLength)
                return false;
            lock (_sync)
            {
                if (_agent == null || RemoteDescription == null)
                {
                    // kept until the description comes, of a number: a peer that trickles without end holds no more
                    if (_pendingCandidates.Count >= MaxPendingCandidates)
                        return false;
                    _pendingCandidates.Add(candidate);
                    return true;
                }
            }
            return _agent.AddRemoteCandidate(candidate);
        }

        /// <summary>A track to send, send-only: see <see cref="AddTrack(string, MediaDirection, RtpFormat[])"/>.</summary>
        public MediaTrack AddTrack(string kind, params RtpFormat[] formats) => AddTrack(kind, MediaDirection.SendOnly, formats);

        /// <summary>
        /// A track: of the kind - "audio", "video" - the direction asked for, and its formats, in the order of preference. Of a
        /// payload type another track has, of the same codec alone (RFC 9143 7.5). Offered, of a media description of its own;
        /// or answering, of the first media description of an offer of its kind and of a format of its - of the name, clock
        /// rate and channels, and of H.264 its packetization mode - that no other track took, and of a direction left of the
        /// offer's and its own. Of video, of no feedback given, "nack", "nack pli" and "ccm fir" are offered of each format.
        /// Once the first offer and answer are done, a negotiation is needed of it: <see cref="NegotiationNeeded"/>.
        /// </summary>
        public MediaTrack AddTrack(string kind, MediaDirection direction, params RtpFormat[] formats) => AddTrack(kind, direction, null, formats);

        /// <summary>
        /// A track of video of simulcast (RFC 8853): of the RIDs of its layers, of 1 to 16 letters and digits each, in the
        /// order of the offer - "a=rid:&lt;rid&gt; send", "a=simulcast:send" - each layer of a source of its own, its packets of
        /// its RID, sent of <see cref="SendRtp(MediaTrack, string, ReadOnlySpan{byte}, uint, bool, int)"/>. Of a peer that
        /// takes no simulcast, as a browser that receives does not, the first layer alone is sent, as one stream. Else as
        /// <see cref="AddTrack(string, MediaDirection, RtpFormat[])"/>.
        /// </summary>
        public MediaTrack AddTrack(string kind, MediaDirection direction, string[] rids, params RtpFormat[] formats)
        {
            if (rids != null && (kind != "video" || rids.Length == 0 || rids.Length > 8 || rids.Distinct().Count() != rids.Length
                || rids.Any(r => string.IsNullOrEmpty(r) || r.Length > 16 || !r.All(char.IsLetterOrDigit))))
                throw new ArgumentException("The RIDs of a track of video of simulcast are 1 to 8, distinct, each of 1 to 16 letters and digits.", nameof(rids));
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            if (kind != "audio" && kind != "video")
                throw new ArgumentException("A track is of audio or of video.", nameof(kind));
            if (formats == null || formats.Length == 0)
                throw new ArgumentException("A track is of one format at least.", nameof(formats));
            MediaTrack track;
            lock (_sync)
            {
                var others = _tracks.SelectMany(t => t.Formats.Concat(t.LocalFormats ?? Array.Empty<RtpFormat>())).ToList();
                var own = new HashSet<int>();
                foreach (var format in formats)
                {
                    if (format.ClockRate <= 0 || string.IsNullOrEmpty(format.Name))
                        throw new ArgumentException($"The format of {format.PayloadType} has no name or no clock rate.", nameof(formats));
                    if (format.PayloadType < 0 || format.PayloadType > 127 || !own.Add(format.PayloadType)
                        || others.Any(o => o.PayloadType == format.PayloadType && !IsSameCodec(o, format)))
                        throw new ArgumentException($"The payload type {format.PayloadType} is not one of its own.", nameof(formats));
                }
                // an RTX payload type this side chose makes way for a format given, while its track is not yet offered
                foreach (var other in _tracks.Where(t => t.Rtx.Any(r => own.Contains(r.PayloadType))))
                {
                    if (other.Mid != null)
                        throw new ArgumentException($"A payload type of {string.Join(", ", own)} is another track's, of RTX.", nameof(formats));
                    var taken = new HashSet<int>(others.Select(o => o.PayloadType).Concat(_tracks.SelectMany(t => t.Rtx.Select(r => r.PayloadType))).Concat(own));
                    other.SetRtx(other.Rtx.Select(r => !own.Contains(r.PayloadType) ? r.Format
                        : new RtpFormat { PayloadType = Enumerable.Range(96, 32).First(taken.Add), Name = r.Format.Name, ClockRate = r.Format.ClockRate, Parameters = r.Format.Parameters }).ToList());
                }

                var given = formats.ToList();
                track = new MediaTrack(kind, null, given, direction, NewSender(), given);
                // of video, an RTX format of each, offered (RFC 4588), of payload types no track has
                if (kind == "video")
                {
                    var used = new HashSet<int>(others.Select(o => o.PayloadType).Concat(_tracks.SelectMany(t => t.Rtx.Select(r => r.PayloadType))).Concat(own));
                    var rtx = new List<RtpFormat>();
                    foreach (var format in given)
                    {
                        int free = Enumerable.Range(96, 32).FirstOrDefault(pt => !used.Contains(pt));
                        if (free == 0)
                            break;
                        used.Add(free);
                        rtx.Add(new RtpFormat { PayloadType = free, Name = "rtx", ClockRate = format.ClockRate, Parameters = "apt=" + format.PayloadType.ToString(CultureInfo.InvariantCulture) });
                    }
                    track.SetRtx(rtx);
                }
                // of simulcast, a source of each layer, the first the track's
                if (rids != null)
                    track.SendLayers = rids.Select((rid, i) => new SendLayer { Rid = rid, Sender = i == 0 ? track.Sender : null, Active = i == 0 }).ToArray();
                Own(track);
                _tracks.Add(track);
                foreach (var layer in track.SendLayers)
                    layer.Sender ??= NewSender();
            }
            NeedNegotiation();
            return track;
        }

        // a source of its own, of a random first sequence number (RFC 3550 5.1); of _sync held
        private RtpSender NewSender()
        {
            byte[] random = new byte[6];
            uint ssrc;
            do
            {
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(random);
                ssrc = BinaryPrimitives.ReadUInt32LittleEndian(random);
            }
            while (ssrc == 0 || ssrc == _ssrc || _tracks.Any(t => t.UsesSsrc(ssrc) || t.SendLayers.Any(l => l.Sender?.Ssrc == ssrc || l.Sender?.RtxSsrc == ssrc)));
            uint rtxSsrc;
            byte[] rtxRandom = new byte[6];
            do
            {
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(rtxRandom);
                rtxSsrc = BinaryPrimitives.ReadUInt32LittleEndian(rtxRandom);
            }
            while (rtxSsrc == 0 || rtxSsrc == ssrc || rtxSsrc == _ssrc || _tracks.Any(t => t.UsesSsrc(rtxSsrc) || t.SendLayers.Any(l => l.Sender?.Ssrc == rtxSsrc || l.Sender?.RtxSsrc == rtxSsrc)));
            return new RtpSender(ssrc, BinaryPrimitives.ReadUInt16LittleEndian(random.AsSpan(4)), _options.RetransmissionHistory, _options.MaxRetransmissionsPerSecond,
                rtxSsrc, BinaryPrimitives.ReadUInt16LittleEndian(rtxRandom.AsSpan(4)));
        }

        /// <summary>
        /// An offer of the tracks: of the media descriptions negotiated, each in its place - of a track stopped, or rejected, of
        /// a port of 0 - and of each track added since, a new one after them; its DTLS "actpass". The first gathers the
        /// candidates - in the offer itself, and told of as <see cref="LocalCandidate"/> too - its ICE agent controlling unless
        /// lite; a later one, of either side, is of the candidates gathered and the credentials as they are. The answer is of
        /// <see cref="SetAnswer"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">Of a first offer of no tracks nor data channels, or of an offer or an answer under way.</exception>
        public async Task<string> CreateOfferAsync(CancellationToken cancellationToken = default)
        {
            BeginNegotiation();
            try
            {
                bool first;
                List<MediaLine> lines;
                lock (_sync)
                {
                    if (SignalingState != SignalingState.Stable)
                        throw new InvalidOperationException("An offer is under way: its answer is of SetAnswer.");
                    first = _agent == null;
                    if (first && !_tracks.Any(t => !t.IsStopped) && _channels == null)
                        throw new InvalidOperationException("No track to offer: AddTrack or CreateDataChannel first.");
                    lines = OfferLines();
                    if (first)
                    {
                        // RFC 8445 6.1.1: the offerer controls, unless it is lite
                        _options.Ice.Role = _options.Ice.Lite ? IceRole.Controlled : IceRole.Controlling;
                        CreateAgent();
                    }
                    _offeredLines = lines;
                    // what a rollback goes back to
                    _stableLocalDescription = LocalDescription;
                    _neededAtOffer = _negotiationNeeded;
                    _negotiationNeeded = false;
                    SignalingState = SignalingState.HaveLocalOffer;
                }
                IReadOnlyList<IceCandidate> candidates;
                if (first)
                {
                    try
                    {
                        candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        UndoOffer();
                        throw;
                    }
                }
                else
                {
                    _sessionVersion++;
                    candidates = _agent.LocalCandidates;
                }
                LocalDescription = WriteDescription(OfferSections(lines), candidates, allowMixed: true);
                return LocalDescription.ToString();
            }
            finally
            {
                EndNegotiation();
            }
        }

        /// <summary>
        /// Rolls its offer back, unanswered (RFC 8829 4.1.10.2): stable again, of the descriptions and tracks as they were before
        /// it - the tracks it was the first offer of, of no media description again; the changes it was of to be offered again,
        /// <see cref="NegotiationNeeded"/>. Of glare - an offer of the peer's that came while its own is under way - the polite
        /// side rolls back and answers the peer's (<see cref="CreateAnswerAsync"/>); the other side ignores the peer's. Of a
        /// first offer rolled back, its ICE agent is closed: the next offer or answer is of a new one, of its role.
        /// </summary>
        /// <remarks>
        /// The pattern is of a signaling channel that keeps the order of what each side sends, as a WebSocket does: the polite
        /// side's answer is to come before the offer it makes after it, of what it rolled back - else the other side, its own
        /// offer unanswered yet, ignores that offer too, and neither offers again.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Of no offer of its own under way, or of an answer being made.</exception>
        public void Rollback()
        {
            BeginNegotiation();
            try
            {
                if (SignalingState != SignalingState.HaveLocalOffer)
                    throw new InvalidOperationException("Of no offer of its own under way, nothing to roll back.");
                UndoOffer();
                Trace("The offer rolled back");
            }
            finally
            {
                EndNegotiation();
            }
            if (Volatile.Read(ref _negotiationNeeded))
                RaiseNegotiationNeededLater();
        }

        // of the offer under way, nothing left: the mids of the tracks it was the first of, the description before it, the
        // changes it was of to be offered again; of the first offer, its agent closed
        private void UndoOffer()
        {
            IceAgent closed = null;
            lock (_sync)
            {
                foreach (var line in _offeredLines.Skip(_lines.Count))
                {
                    if (line.Track != null && line.Track.CurrentDirection == null)
                        line.Track.Mid = null;
                }
                _offeredLines = null;
                LocalDescription = _stableLocalDescription;
                _stableLocalDescription = null;
                _negotiationNeeded |= _neededAtOffer || _tracks.Any(t => t.Mid == null && !t.IsStopped);
                if (RemoteDescription == null)
                {
                    // of the first offer: no answer to it, nor a negotiation done of which to tell of one needed
                    closed = _agent;
                    _agent = null;
                    _negotiationNeeded = false;
                }
                SignalingState = SignalingState.Stable;
            }
            closed?.Close();
        }

        // the media descriptions negotiated, then one of each track not offered yet, of a mid of its own; of _sync held
        private List<MediaLine> OfferLines()
        {
            var lines = _lines.Select(l => new MediaLine { Kind = l.Kind, Protocol = l.Protocol, Mid = l.Mid, FormatIds = l.FormatIds, Track = l.Track, IsData = l.IsData }).ToList();
            foreach (var track in _tracks.Where(t => t.Mid == null && !t.IsStopped))
            {
                int next = 0;
                while (lines.Any(l => l.Mid == next.ToString(CultureInfo.InvariantCulture)) || _tracks.Any(t => t.Mid == next.ToString(CultureInfo.InvariantCulture)))
                    next++;
                track.Mid = next.ToString(CultureInfo.InvariantCulture);
                lines.Add(new MediaLine { Kind = track.Kind, Protocol = "UDP/TLS/RTP/SAVPF", Mid = track.Mid, Track = track });
            }
            // of the data channels, of none negotiated yet: one after them (RFC 8841 5.1)
            if (_channels != null && !lines.Any(l => l.IsData))
            {
                int next = 0;
                while (lines.Any(l => l.Mid == next.ToString(CultureInfo.InvariantCulture)) || _tracks.Any(t => t.Mid == next.ToString(CultureInfo.InvariantCulture)))
                    next++;
                lines.Add(new MediaLine { Kind = "application", Protocol = "UDP/DTLS/SCTP", Mid = next.ToString(CultureInfo.InvariantCulture), FormatIds = new[] { DataChannelFormat }, IsData = true });
            }
            return lines;
        }

        /// <summary>
        /// The peer's answer to the offer: its ICE credentials, candidates and fingerprint; of the first, the DTLS role it
        /// leaves this one of (RFC 8842 5.3: of "active", the server; of "passive", the client), and ICE begins; of a later
        /// one, the same fingerprint and roles. Of each track offered, the formats it took and the direction left of its own
        /// and the answer's; of one it rejected - of a port of 0, of none of its formats, or of no direction left - stopped.
        /// </summary>
        /// <exception cref="InvalidOperationException">Of no offer under way.</exception>
        /// <exception cref="NotSupportedException">
        /// Of a first answer that takes none of the tracks, of a lite answer to a lite offer, or of a later answer of another
        /// fingerprint or that turns the DTLS roles. Of any of them, nothing of the connection changed.
        /// </exception>
        public void SetAnswer(string answer) => SetAnswer(answer, false);

        /// <summary>
        /// The peer's answer to the offer, as <see cref="SetAnswer(string)"/>: of <paramref name="provisional"/>, a pranswer -
        /// taken as a final one is, its media begun, the offer still under way of <see cref="SignalingState.HaveRemotePrAnswer"/>,
        /// for the final answer, or another provisional one.
        /// </summary>
        public void SetAnswer(string answer, bool provisional)
        {
            BeginNegotiation();
            List<MediaTrack> added;
            try
            {
                if (SignalingState != SignalingState.HaveLocalOffer && SignalingState != SignalingState.HaveRemotePrAnswer)
                    throw new InvalidOperationException("Of no offer under way: CreateOfferAsync first.");

                var remote = SessionDescription.Parse(answer);
                var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new NotSupportedException("The answer rejects every track.");
                var (ufrag, password, fingerprint) = ReadTransport(remote, transport, "answer", nameof(answer));
                bool first = RemoteDescription == null;
                // an answer of no "setup" is of the default of an actpass offer's answerer: "active" (RFC 8842 5.2)
                string setup = remote.GetAttribute(transport, "setup") ?? "active";
                if (!first)
                {
                    CheckFingerprint(fingerprint, "answer");
                    if ((setup == "active" && _isDtlsClient) || (setup == "passive" && !_isDtlsClient))
                        throw new NotSupportedException("The answer turns the DTLS roles: a new DTLS association is not done.");
                }
                bool remoteLite = remote.HasAttribute("ice-lite");
                if (remoteLite && _agent.IsLite)
                    throw new NotSupportedException("The answerer is ICE lite, and so is this offerer: neither would check a pair.");

                // of each track offered, the media description of its mid, or of its place; what is left of it
                var taken = new List<(MediaTrack Track, MediaDescription Media, List<RtpFormat> Formats, List<RtpFormat> Rtx, List<RtpFormat> Fec, MediaDirection Direction)>();
                var lines = _offeredLines;
                // of the data channels offered, the answer's media description of their mid, of none rejected
                MediaDescription data = null;
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].IsData)
                    {
                        data = remote.Media.FirstOrDefault(m => m.Mid == lines[i].Mid && !IsRejected(m));
                        continue;
                    }
                    var track = lines[i].Track;
                    if (track == null || track.IsStopped)
                        continue;
                    var media = remote.Media.FirstOrDefault(m => m.Mid == lines[i].Mid) ?? (i < remote.Media.Count ? remote.Media[i] : null);
                    // of the answerer's direction, the one left of this side's: of none left, rejected as of its port 0
                    var negotiated = media == null ? MediaDirection.Inactive : Intersect(track.Direction, Reverse(ParseDirection(media.GetDirection(remote))));
                    var formats = media == null || IsRejected(media) || negotiated == MediaDirection.Inactive
                        ? new List<RtpFormat>()
                        : media.GetFormats().Where(f => track.Formats.Any(o => o.PayloadType == f.PayloadType) && IsCodec(f)).ToList();
                    // of the FEC and RTX offered, what the answer kept of the formats it took
                    var fec = media == null ? new List<RtpFormat>() : media.GetFormats().Where(f => track.Fec.Any(o => o.PayloadType == f.PayloadType)).ToList();
                    var rtx = media == null ? new List<RtpFormat>() : RtxOf(media.GetFormats().Where(f => track.Rtx.Any(o => o.PayloadType == f.PayloadType)), formats.Concat(fec));
                    taken.Add((track, media, formats, rtx, fec, negotiated));
                }
                if (first && taken.All(t => t.Formats.Count == 0) && data == null)
                    throw new NotSupportedException("The answer rejects every track.");

                lock (_sync)
                {
                    var receiving = new HashSet<MediaTrack>(_tracks.Where(t => t.IsReceiving));
                    var received = new List<(MediaTrack, MediaDescription)>();
                    foreach (var (track, media, formats, rtx, fec, negotiated) in taken)
                    {
                        if (formats.Count == 0)
                        {
                            track.IsRejected = true;
                            track.IsStopped = true;
                            track.CurrentDirection = MediaDirection.Inactive;
                            Trace($"The answer rejects {track.Kind} {track.Mid}");
                            continue;
                        }
                        track.Formats = formats;
                        track.SetRtx(rtx);
                        track.SetFec(fec);
                        track.CurrentDirection = negotiated;
                        Negotiated(track, media);
                        if (Receives(negotiated))
                            received.Add((track, media));
                    }
                    if (first)
                    {
                        SetRemoteFingerprint(fingerprint);
                        _isDtlsClient = setup == "passive";
                        if (_channels != null)
                            _channels.IsDtlsClient = _isDtlsClient;
                    }
                    if (data != null)
                        SetRemoteSctp(data);
                    else if (lines.Any(l => l.IsData))
                        Trace("The answer rejects the data channels");
                    _lines = lines.Select(l => new MediaLine
                    {
                        Kind = l.Kind,
                        Protocol = l.Protocol,
                        Mid = l.Mid,
                        FormatIds = l.Track != null ? l.Track.Formats.Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)).ToList() : l.FormatIds,
                        Track = l.Track,
                        IsData = l.IsData && data != null,
                    }).ToList();
                    // of a provisional answer, the offer kept for the final one
                    if (!provisional)
                        _offeredLines = null;
                    _demux = RtpDemux.Create(received, first ? null : _demux);
                    SignalingState = provisional ? SignalingState.HaveRemotePrAnswer : SignalingState.Stable;
                    added = _tracks.Where(t => t.IsReceiving && !receiving.Contains(t)).ToList();
                }

                RemoteDescription = remote;
                _agent.SetRemoteLite(remoteLite);
                if (first)
                {
                    Begin(remote, ufrag, password);
                }
                else
                {
                    if (_agent.SetRemoteCredentials(ufrag, password))
                        Trace("ICE restart of the answer");
                    AddRemoteCandidates(remote);
                }
            }
            finally
            {
                EndNegotiation();
            }
            Negotiated(added);
        }

        #endregion // Offer and answer

        #region Descriptions written

        // a media description this connection writes, of a track it offers or of a media description of the peer's offer
        private sealed class MediaSection
        {
            public string Kind;
            public string Protocol;
            public string Mid;
            // of one rejected: its port 0, of the formats of the offer as they were (RFC 8866 5.14)
            public bool IsRejected;
            public IReadOnlyList<string> RejectedFormatIds;
            public IReadOnlyList<RtpFormat> Formats;
            // its formats of FEC and of RTX, after the others
            public IReadOnlyList<RtpFormat> Fec;
            public IReadOnlyList<RtpFormat> Rtx;
            // of simulcast received, the RIDs of its layers; of simulcast sent, those of its layers it offers or the answer takes
            public IReadOnlyList<string> Rids;
            public IReadOnlyList<string> SendRids;
            public Func<RtpFormat, IEnumerable<string>> Feedback;
            public string Setup;
            public MediaDirection Direction;
            public bool ReducedSize;
            // its header extensions, "a=extmap" of each (RFC 8285)
            public List<(int Id, string Uri)> Extensions;
            // of one that sends, its source and its "a=msid"
            public MediaTrack Track;
            // of the data channels: "a=sctp-port" and "a=max-message-size", of no formats nor direction
            public bool IsData;
            // of an answer to an offer of "a=sctpmap": of the port as its format, and "a=sctpmap" of it
            public bool SctpMap;
        }

        // of a port of 0, rejected - unless of "a=bundle-only" (RFC 8843 6): of the BUNDLE transport alone, as Firefox offers
        // each media description but the first of its kind, of its bundle policy "balanced" (RFC 8829 4.1.1)
        private static bool IsRejected(MediaDescription media) => media.Port == 0 && !media.HasAttribute("bundle-only");

        private static bool Sends(MediaDirection direction) => direction == MediaDirection.SendRecv || direction == MediaDirection.SendOnly;

        private static bool Receives(MediaDirection direction) => direction == MediaDirection.SendRecv || direction == MediaDirection.RecvOnly;

        private static MediaDirection ToDirection(bool sends, bool receives)
            => sends ? (receives ? MediaDirection.SendRecv : MediaDirection.SendOnly) : (receives ? MediaDirection.RecvOnly : MediaDirection.Inactive);

        // of what both sides ask, what is left: to send, of one that sends and one that receives (RFC 8829 5.3.1)
        private static MediaDirection Intersect(MediaDirection local, MediaDirection offered)
            => ToDirection(Sends(local) && Sends(offered), Receives(local) && Receives(offered));

        // the peer's direction, of this side: of its sendonly, this one's recvonly
        private static MediaDirection Reverse(MediaDirection direction) => ToDirection(Receives(direction), Sends(direction));

        private static MediaDirection ParseDirection(string direction)
        {
            switch (direction)
            {
                case "sendonly": return MediaDirection.SendOnly;
                case "recvonly": return MediaDirection.RecvOnly;
                case "inactive": return MediaDirection.Inactive;
                default: return MediaDirection.SendRecv;
            }
        }

        private static string ToSdp(MediaDirection direction)
        {
            switch (direction)
            {
                case MediaDirection.SendRecv: return "sendrecv";
                case MediaDirection.SendOnly: return "sendonly";
                case MediaDirection.RecvOnly: return "recvonly";
                default: return "inactive";
            }
        }

        // of each media description offered, of a track: its formats - of one negotiated, those negotiated - its DTLS
        // "actpass"; of a format given, its feedback, or of video of none given, NACK, PLI and FIR; of one negotiated, what
        // this side does of the feedback. Of one stopped or rejected, its port 0
        private List<MediaSection> OfferSections(List<MediaLine> lines)
        {
            return lines.Select(line =>
            {
                var track = line.Track;
                if (line.IsData)
                    return new MediaSection { Kind = line.Kind, Protocol = line.Protocol, Mid = line.Mid, Setup = "actpass", Direction = MediaDirection.Inactive, IsData = true };
                if (track == null || track.IsStopped)
                {
                    return new MediaSection
                    {
                        Kind = line.Kind,
                        Protocol = line.Protocol,
                        Mid = line.Mid,
                        IsRejected = true,
                        RejectedFormatIds = line.FormatIds ?? track?.Formats.Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)).ToList(),
                    };
                }
                var direction = track.Direction;
                return new MediaSection
                {
                    Kind = track.Kind,
                    Protocol = line.Protocol,
                    Mid = track.Mid,
                    Formats = track.Formats,
                    Fec = track.Fec,
                    Rtx = track.Rtx.Select(r => r.Format).ToList(),
                    Feedback = format => track.LocalFormats != null && track.LocalFormats.Contains(format)
                        ? (format.Feedback.Count > 0 || track.Kind != "video" ? (IEnumerable<string>)format.Feedback : new[] { "nack", "nack pli", "ccm fir", "goog-remb" })
                            .Union(_options.TransportFeedback ? new[] { "transport-cc" } : Array.Empty<string>()).Where(type => _options.TransportFeedback || type != "transport-cc")
                        : AnswerFeedback(format, direction),
                    Setup = "actpass",
                    Direction = direction,
                    Extensions = RtpExtensions.Offered(_extensionIds, track.Kind, _options.TransportFeedback),
                    SendRids = Sends(direction) && track.SendLayers.Length > 0 ? track.SendLayers.Select(l => l.Rid).ToList() : null,
                    Track = track,
                };
            }).ToList();
        }

        // of each media description of the offer, the answer's: of what was taken of it, its track's formats and direction; the
        // rest rejected
        private List<MediaSection> AnswerSections(SessionDescription offer, List<Answered> answered)
        {
            return offer.Media.Select((media, i) => answered[i] is Answered a
                ? a.IsData
                ? new MediaSection { Kind = media.Kind, Protocol = media.Protocol, Mid = media.Mid, Setup = _isDtlsClient ? "active" : "passive", Direction = MediaDirection.Inactive, IsData = true, SctpMap = !media.FormatIds.Contains(DataChannelFormat) }
                : new MediaSection
                {
                    Kind = media.Kind,
                    Protocol = media.Protocol,
                    Mid = media.Mid,
                    Formats = a.Formats,
                    Fec = a.Fec,
                    Rtx = a.Rtx,
                    Rids = a.Rids,
                    // of an offer of simulcast it receives, of the layers of this track's it takes
                    SendRids = a.Track != null && Sends(a.Direction) && SimulcastOf(media, "recv").Count > 0
                        ? a.Track.SendLayers.Where(l => l.Active).Select(l => l.Rid).ToList() : null,
                    Feedback = format => AnswerFeedback(format, a.Direction),
                    Setup = _isDtlsClient ? "active" : "passive",
                    Direction = a.Direction,
                    ReducedSize = media.HasAttribute("rtcp-rsize"),
                    // of the offer's header extensions, those supported, of the offer's IDs (RFC 8285 6)
                    Extensions = RtpExtensions.Answered(media, _options.TransportFeedback),
                    Track = a.Track,
                }
                : new MediaSection
                {
                    Kind = media.Kind,
                    Protocol = media.Protocol,
                    Mid = media.Mid,
                    IsRejected = true,
                    RejectedFormatIds = media.FormatIds,
                }).ToList();
        }

        // of the offer's feedback of a format, what this side does: of one that receives, the PLI it sends; of one that sends,
        // the NACK, PLI and FIR it answers
        private IEnumerable<string> AnswerFeedback(RtpFormat format, MediaDirection direction)
        {
            return format.Feedback.Where(type =>
                type == "transport-cc" ? _options.TransportFeedback && (Receives(direction) || Sends(direction))
                : type == "nack pli" ? Receives(direction) || Sends(direction)
                : type == "nack" ? Receives(direction) || Sends(direction)
                : (type == "ccm fir" || type == "goog-remb") && Sends(direction)).ToList();
        }

        // of an offer, or of an answer to an offer of it: "a=extmap-allow-mixed" (RFC 8285 6), of extensions of both forms the
        // peer may send, as this side reads both
        private SessionDescription WriteDescription(IReadOnlyList<MediaSection> sections, IReadOnlyList<IceCandidate> candidates, bool allowMixed)
        {
            var description = new SessionDescription();
            description.Lines.Add(new SdpLine('v', "0"));
            // one session, its version up of each answer (RFC 8866 5.2)
            description.Lines.Add(new SdpLine('o', $"- {_sessionId} {_sessionVersion.ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1"));
            description.Lines.Add(new SdpLine('s', "-"));
            description.Lines.Add(new SdpLine('t', "0 0"));
            if (_agent.IsLite)
                description.Lines.Add(SdpLine.Attribute("ice-lite"));
            if (allowMixed)
                description.Lines.Add(SdpLine.Attribute("extmap-allow-mixed"));
            var mids = sections.Where(s => !s.IsRejected && s.Mid != null).Select(s => s.Mid).ToList();
            if (mids.Count > 0)
                description.Lines.Add(SdpLine.Attribute("group", "BUNDLE " + string.Join(" ", mids)));
            if (sections.Any(s => !s.IsRejected && Sends(s.Direction)))
                description.Lines.Add(SdpLine.Attribute("msid-semantic", " WMS " + _streamId));

            // the candidates of the one transport, in its first media description, gathered all
            bool first = true;
            foreach (var section in sections)
            {
                description.Media.Add(section.IsRejected ? WriteRejected(section) : WriteMedia(section, first ? candidates : null));
                first &= section.IsRejected;
            }
            return description;
        }

        private static MediaDescription WriteRejected(MediaSection section)
        {
            var media = new MediaDescription { Kind = section.Kind, Port = 0, Protocol = section.Protocol };
            media.FormatIds.AddRange(section.RejectedFormatIds);
            media.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
            if (section.Mid != null)
                media.Lines.Add(SdpLine.Attribute("mid", section.Mid));
            media.Lines.Add(SdpLine.Attribute("inactive"));
            return media;
        }

        private MediaDescription WriteMedia(MediaSection section, IReadOnlyList<IceCandidate> candidates)
        {
            bool sends = Sends(section.Direction);
            var media = new MediaDescription { Kind = section.Kind, Port = 9, Protocol = section.Protocol };
            media.FormatIds.AddRange(section.IsData ? new[] { section.SctpMap ? SctpPort : DataChannelFormat } : section.Formats.Concat(section.Fec ?? Array.Empty<RtpFormat>()).Concat(section.Rtx ?? Array.Empty<RtpFormat>()).Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)));
            media.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
            if (!section.IsData)
                media.Lines.Add(SdpLine.Attribute("rtcp", "9 IN IP4 0.0.0.0"));
            media.Lines.Add(SdpLine.Attribute("ice-ufrag", _agent.LocalUfrag));
            media.Lines.Add(SdpLine.Attribute("ice-pwd", _agent.LocalPassword));
            media.Lines.Add(SdpLine.Attribute("ice-options", "trickle"));
            media.Lines.Add(SdpLine.Attribute("fingerprint", "sha-256 " + LocalFingerprint));
            media.Lines.Add(SdpLine.Attribute("setup", section.Setup));
            if (section.Mid != null)
                media.Lines.Add(SdpLine.Attribute("mid", section.Mid));
            if (section.IsData)
            {
                // SCTP's port, as browsers have it, and the messages it takes: no larger than its receive window
                if (section.SctpMap)
                    media.Lines.Add(SdpLine.Attribute("sctpmap", SctpPort + " " + DataChannelFormat + " 1024"));
                else
                    media.Lines.Add(SdpLine.Attribute("sctp-port", SctpPort));
                media.Lines.Add(SdpLine.Attribute("max-message-size", "262144"));
                if (candidates != null)
                {
                    foreach (var candidate in candidates)
                        media.Lines.Add(SdpLine.Attribute("candidate", candidate.ToString().Substring("candidate:".Length)));
                    media.Lines.Add(SdpLine.Attribute("end-of-candidates"));
                }
                return media;
            }
            if (sends)
                media.Lines.Add(SdpLine.Attribute("msid", _streamId + " " + section.Track.Id));
            media.Lines.Add(SdpLine.Attribute(ToSdp(section.Direction)));
            media.Lines.Add(SdpLine.Attribute("rtcp-mux"));
            if (section.ReducedSize)
                media.Lines.Add(SdpLine.Attribute("rtcp-rsize"));
            foreach (var (id, uri) in section.Extensions)
                media.Lines.Add(SdpLine.Attribute("extmap", id.ToString(CultureInfo.InvariantCulture) + " " + uri));
            if (section.Rids != null && section.Rids.Count > 0)
            {
                // of simulcast received: of each layer, its RID, and the layers (RFC 8853 5.3)
                foreach (string rid in section.Rids)
                    media.Lines.Add(SdpLine.Attribute("rid", rid + " recv"));
                media.Lines.Add(SdpLine.Attribute("simulcast", "recv " + string.Join(";", section.Rids)));
            }
            bool simulcast = section.SendRids != null && section.SendRids.Count > 0;
            if (simulcast)
            {
                // of simulcast sent: of each layer, its RID, and the layers; its sources of their RIDs alone, as browsers have them
                foreach (string rid in section.SendRids)
                    media.Lines.Add(SdpLine.Attribute("rid", rid + " send"));
                media.Lines.Add(SdpLine.Attribute("simulcast", "send " + string.Join(";", section.SendRids)));
            }

            foreach (var format in section.Formats)
            {
                string id = format.PayloadType.ToString(CultureInfo.InvariantCulture);
                string channels = format.Channels > 1 ? "/" + format.Channels.ToString(CultureInfo.InvariantCulture) : "";
                media.Lines.Add(SdpLine.Attribute("rtpmap", $"{id} {format.Name}/{format.ClockRate.ToString(CultureInfo.InvariantCulture)}{channels}"));
                foreach (string type in section.Feedback(format))
                    media.Lines.Add(SdpLine.Attribute("rtcp-fb", id + " " + type));
                if (!string.IsNullOrEmpty(format.Parameters))
                    media.Lines.Add(SdpLine.Attribute("fmtp", id + " " + format.Parameters));
            }
            foreach (var format in section.Fec ?? Array.Empty<RtpFormat>())
            {
                string id = format.PayloadType.ToString(CultureInfo.InvariantCulture);
                string channels = format.Channels > 1 ? "/" + format.Channels.ToString(CultureInfo.InvariantCulture) : "";
                media.Lines.Add(SdpLine.Attribute("rtpmap", $"{id} {format.Name}/{format.ClockRate.ToString(CultureInfo.InvariantCulture)}{channels}"));
                if (!string.IsNullOrEmpty(format.Parameters))
                    media.Lines.Add(SdpLine.Attribute("fmtp", id + " " + format.Parameters));
            }
            foreach (var format in section.Rtx ?? Array.Empty<RtpFormat>())
            {
                string id = format.PayloadType.ToString(CultureInfo.InvariantCulture);
                media.Lines.Add(SdpLine.Attribute("rtpmap", $"{id} rtx/{format.ClockRate.ToString(CultureInfo.InvariantCulture)}"));
                media.Lines.Add(SdpLine.Attribute("fmtp", id + " " + format.Parameters));
            }

            if (sends && !simulcast)
            {
                // its source, and the stream and track it is of (RFC 5576, RFC 8830)
                string ssrc = section.Track.LocalSsrc.ToString(CultureInfo.InvariantCulture);
                // of RTX, its source of retransmissions with it (RFC 4588 8.1)
                string rtx = section.Rtx != null && section.Rtx.Count > 0 ? section.Track.Sender.RtxSsrc.ToString(CultureInfo.InvariantCulture) : null;
                if (rtx != null)
                    media.Lines.Add(SdpLine.Attribute("ssrc-group", "FID " + ssrc + " " + rtx));
                media.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " cname:" + _cname));
                media.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " msid:" + _streamId + " " + section.Track.Id));
                if (rtx != null)
                {
                    media.Lines.Add(SdpLine.Attribute("ssrc", rtx + " cname:" + _cname));
                    media.Lines.Add(SdpLine.Attribute("ssrc", rtx + " msid:" + _streamId + " " + section.Track.Id));
                }
            }

            if (candidates != null)
            {
                foreach (var candidate in candidates)
                    media.Lines.Add(SdpLine.Attribute("candidate", candidate.ToString().Substring("candidate:".Length)));
                media.Lines.Add(SdpLine.Attribute("end-of-candidates"));
            }
            return media;
        }

        #endregion // Descriptions written

        #region DTLS

        private void StartDtls()
        {
            lock (_sync)
            {
                if (_dtlsStarted || _closed)
                    return;
                _dtlsStarted = true;
                _dtls = new IceDatagramTransport(_agent);
                foreach (byte[] datagram in _earlyDtls ?? new List<byte[]>())
                    _dtls.Enqueue(datagram, 0, datagram.Length);
                _earlyDtls = null;
            }
            _ = RunDtlsAsync();
        }

        // Of no thread of its own: the handshake awaits its datagrams (DoHandshakeAsync of IDatagramArrival), each read on the
        // thread it came of and the rest of the pool's - of a thread of each connection's handshake, 1000 connections set up
        // started 2000 threads, a twentieth of their CPU.
        private async Task RunDtlsAsync()
        {
            try
            {
                await RunDtls().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_closed)
                {
                    Trace($"DTLS failed: {ex.Message}");
                    SetState(PeerConnectionState.Failed);
                }
            }
        }

        private async Task RunDtls()
        {
            IDtlsSrtpPeer peer;
            if (_isDtlsClient)
                peer = new WebRtcDtlsSrtpClient(_certificate);
            else
                peer = new WebRtcDtlsSrtpServer(_certificate);
            peer.OnSessionStarted += (s, e) => OnSessionStarted(e);
            // the peer's close_notify: what DtlsTransport.Receive tells as it tells a timeout, of -1
            peer.OnAlert += (s, e) =>
            {
                Trace($"DTLS alert of the peer: {e.Level} {e.AlertType}");
                if (e.AlertType == TlsAlertTypesEnum.CloseNotify || e.Level == TlsAlertLevelsEnum.Fatal)
                    SetState(PeerConnectionState.Closed);
            };

            Trace($"DTLS handshake as the {(_isDtlsClient ? "client" : "server")}");
            IDtlsTransport transport = null;
            string error = null;
            try
            {
                transport = peer is DtlsClient client
                    ? await client.DoHandshakeAsync(_dtls).ConfigureAwait(false)
                    : await ((DtlsServer)peer).DoHandshakeAsync(_dtls).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            if (transport == null)
            {
                if (!_closed)
                {
                    Trace($"DTLS handshake failed: {error}");
                    SetState(PeerConnectionState.Failed);
                }
                return;
            }
            if (_srtp == null)
            {
                // the peer's certificate was not the one of the offer
                transport.Close();
                SetState(PeerConnectionState.Failed);
                return;
            }
            _dtlsTransport = transport;

            _reportTimer = new Timer(_ => SendReports(), null, _options.ReportInterval, _options.ReportInterval);
            if (_options.ReorderDelay > TimeSpan.Zero)
                _reorderTimer = new Timer(_ => TickReorders(), null, 10, 10);
            if (_options.Pacing)
                _pacer = new Pacer((packet, length) => _agent.SendInPlace(packet, SendRoom, length), (sequence, length) =>
                {
                    if (sequence >= 0)
                        _estimator.Sent((ushort)sequence, length, TransportFeedback.NowMicroseconds());
                }, (long)(_estimator.Estimate * PacingFactor), _options.PaceAtSourceRate ? PacingFactor : 0);
            SetState(PeerConnectionState.Connected);
            ConnectSctp();

            // no thread waits on DTLS after the handshake: what comes of it - SCTP of the data channels, retransmissions of its
            // end, the peer's close_notify - is read as it comes (DrainDtls), and what came during the handshake's last steps
            // now. A thread of each connection was of 2000 threads of 1000 connections of data channels, each woken of every
            // packet: of most of the kernel's time of each message. SharpDTLS retransmits of a timer of its own, of no read.
            _dtlsBuffer = new byte[transport.GetReceiveLimit()];
            _dtlsUp = true;
            DrainDtls();
        }

        // What DTLS has queued, read on the thread it came of, of a wait of none: of one call at a time, the others' datagrams
        // read of the one reading - none waits on it, and none is missed, as it reads again of each call made while it read.
        // Of SCTP of one thread at a time so, as of the thread of DTLS before.
        private void DrainDtls()
        {
            if (Interlocked.Increment(ref _dtlsDrains) != 1)
                return;
            while (true)
            {
                int calls = Volatile.Read(ref _dtlsDrains);
                var transport = _dtlsTransport;
                if (_dtlsUp && transport != null && !_closed)
                {
                    try
                    {
                        int length;
                        while (!_closed && (length = transport.Receive(_dtlsBuffer, 0, _dtlsBuffer.Length, 0)) >= 0)
                        {
                            if (length > 0)
                                _sctp?.Receive(_dtlsBuffer, 0, length);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!_closed)
                        {
                            Trace($"DTLS closed: {ex.Message}");
                            SetState(PeerConnectionState.Closed);
                        }
                    }
                }
                if (Interlocked.CompareExchange(ref _dtlsDrains, 0, calls) == calls)
                    return;
            }
        }

        private void OnSessionStarted(DtlsSessionStartedEventArgs e)
        {
            string algorithm = _remoteFingerprintAlgorithm.Replace("-", "").ToUpperInvariant();
            string fingerprint = DtlsCertificateUtils.Fingerprint(e.PeerCertificate, algorithm);
            if (!string.Equals(fingerprint, _remoteFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                Trace($"The peer's certificate is not of the offer's fingerprint: {fingerprint}, not {_remoteFingerprint}");
                return;
            }
            Trace($"DTLS-SRTP keys of {e.Context.DecodeRtpContext.ProtectionProfile.Cipher}");
            _srtp = new ThreadSafeSrtpSessionContext(e.Context);
        }

        #endregion // DTLS

        #region Receiving

        private void OnIceStateChanged(object sender, IceConnectionState state)
        {
            if (state == IceConnectionState.Failed)
                SetState(PeerConnectionState.Failed);
            else if (state == IceConnectionState.Disconnected)
                SetState(PeerConnectionState.Disconnected);
            else if (state == IceConnectionState.Connected && State == PeerConnectionState.Disconnected)
                SetState(PeerConnectionState.Connected);
        }

        private void OnIceData(object sender, IceDataReceivedEventArgs e)
        {
            if (e.Count == 0)
                return;
            byte first = e.Buffer[e.Offset];
            if (IceDatagramTransport.IsDtls(first))
            {
                // the peer's ClientHello, of the path its check validated, before this side selected it: kept, as lost it is sent
                //  again only a second later; of a handshake record alone, two at most, of the agent's authenticated peer alone
                if (_dtls == null && first == 22 && e.Count <= 1472)
                {
                    lock (_sync)
                    {
                        if (_dtls == null)
                        {
                            if (!_closed && (_earlyDtls ??= new List<byte[]>(2)).Count < 2)
                                _earlyDtls.Add(e.Buffer.AsSpan(e.Offset, e.Count).ToArray());
                            return;
                        }
                    }
                }
                _dtls?.Enqueue(e.Buffer, e.Offset, e.Count);
                if (_dtlsUp)
                    DrainDtls();
                return;
            }
            if (first < 128 || first > 191 || e.Count < 12)
                return;

            var srtp = _srtp;
            if (srtp == null)
                return;

            // undone in place: the buffer is the agent's, of the datagram alone, until the event returns
            byte[] buffer = e.Buffer;
            byte[] relayed = null;
            if (e.Offset != 0)
            {
                // of a relay, of the connection's own: of no allocation of each packet
                relayed = Interlocked.Exchange(ref _relayed, null);
                if (relayed == null || relayed.Length < e.Count)
                    relayed = new byte[e.Count];
                buffer = relayed;
                Buffer.BlockCopy(e.Buffer, e.Offset, buffer, 0, e.Count);
            }
            try
            {
                OnSrtp(srtp, buffer, e.Count);
            }
            finally
            {
                if (relayed != null)
                    _relayed = relayed;
            }
        }

        // an SRTP or SRTCP packet of the datagram, at the start of the buffer
        private void OnSrtp(ISrtpContext srtp, byte[] buffer, int count)
        {
            DateTime arrival = DateTime.UtcNow;

            if (RTCPUtilities.IsRTCP(buffer.AsSpan(0, count)))
            {
                if (srtp.UnprotectRtcp(buffer, count, out int length) != 0)
                    return;
                // of the connection's own, its lists and reports of the last packet's reused: of no allocation
                var packet = Interlocked.Exchange(ref _rtcpPacket, null) ?? new RtcpPacketEventArgs();
                var reports = packet._senderReports;
                RTCPUtilities.ReadSenderReports(buffer.AsSpan(0, length), reports);
                lock (_sync)
                {
                    foreach (var report in reports)
                    {
                        if (_statistics.TryGetValue(report.SSRC, out var statistics))
                            statistics.RecordSenderReportArrival(report.CompactNTP);
                    }
                }
                RTCPUtilities.ReadReportBlocks(buffer.AsSpan(0, length), packet._reportBlocks);
                OnReportBlocks(packet._reportBlocks, arrival);
                OnFeedback(buffer, length);
                RtcpPacketReceived?.Invoke(this, packet.Set(buffer, length, arrival));
                _rtcpPacket = packet;
            }
            else
            {
                // lost as it comes, of the header SRTP leaves in the clear: before SRTP has seen its index
                if (DropIncoming?.Invoke(BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8)), BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2))) == true)
                    return;
                int result = srtp.UnprotectRtp(buffer, count, out int length);
                if (result != 0 || length < 12)
                {
                    if (++_unprotectFailures <= 5)
                        Trace($"SRTP of an RTP packet not undone: {result}, of {count} bytes");
                    return;
                }
                int payloadType = buffer[1] & 0x7F;
                var demux = _demux;
                if (_feedbackTimer == null)
                {
                    lock (_arrivals)
                    {
                        if (_feedbackTimer == null && !_feedbackStopped)
                            _feedbackTimer = new Timer(_ => SendTransportFeedback(), null, FeedbackIntervalMilliseconds, FeedbackIntervalMilliseconds);
                    }
                }
                // of the transport-wide sequence number, its arrival, told of in the next feedback
                if (demux.TransportSequenceExtensionId != 0 && _options.TransportFeedback && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.TransportSequenceExtensionId, out var transport) && transport.Length >= 2)
                    _arrivals.Record(BinaryPrimitives.ReadUInt16BigEndian(transport), BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8)), TransportFeedback.NowMicroseconds());
                var track = demux.Route(buffer.AsSpan(0, length));
                // of a track stopped, nothing more, though the peer is yet to be told
                if (track == null || track.IsStopped)
                    return;
                // of RTX (RFC 4588 4): the packet it retransmits, undone in place - its source, its sequence number of the
                // first 2 bytes of the payload, its payload type the one the RTX one is of; of no payload, as of padding alone
                // of the peer's probes, nothing
                int apt = track.AptOf(payloadType);
                if (apt >= 0)
                {
                    length = Unwrap(demux, track, buffer, length, apt);
                    if (length == 0)
                        return;
                    payloadType = apt;
                }

                // of RED (RFC 2198): the packet of its primary block, undone in place; of a primary block of ULPFEC, the packet
                // it recovers, if one; of a redundant block of audio, the packet before it, if it is missing
                if (payloadType == track.RedPayloadType)
                {
                    Interlocked.Increment(ref _redReceived);
                    int at = HeaderLength(buffer, length);
                    int end = (buffer[0] & 0x20) != 0 ? length - buffer[length - 1] : length;
                    if (at >= end || !Red.Parse(buffer.AsSpan(at, end - at), out int primaryType, out int primaryOffset, out int primaryLength,
                        out int redundantType, out int redundantTimestampOffset, out int redundantOffset, out int redundantLength))
                        return;
                    if (primaryType == track.UlpfecPayloadType)
                    {
                        Interlocked.Increment(ref _fecReceived);
                        OnFec(track, buffer, length, buffer.AsSpan(at + primaryOffset, primaryLength), arrival);
                        return;
                    }
                    if (redundantLength >= 0 && track.Kind == "audio")
                        OnRedundancy(track, buffer, at, buffer.AsSpan(at + redundantOffset, redundantLength), redundantType, redundantTimestampOffset, arrival);
                    Buffer.BlockCopy(buffer, at + primaryOffset, buffer, at, primaryLength);
                    buffer[0] &= 0xDF;
                    buffer[1] = (byte)((buffer[1] & 0x80) | primaryType);
                    length = at + primaryLength;
                    payloadType = primaryType;
                }
                if (track.GetFormat(payloadType) == null)
                    return;
                OnMedia(track, buffer, length, arrival, deliver: true, origin: apt >= 0 ? Origin.Retransmitted : Origin.Received);
            }
        }

        // of an RTP packet, the bytes of its header: of its CSRCs and its extensions
        private static int HeaderLength(byte[] buffer, int length)
        {
            int at = 12 + 4 * (buffer[0] & 0x0F);
            if ((buffer[0] & 0x10) != 0 && length >= at + 4)
                at += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(at + 2));
            return Math.Min(at, length);
        }

        // of a packet of FEC: its sequence number taken - of the source's statistics, NACKs and order - and the packet it
        // recovers, if one, handed up as one received
        private void OnFec(MediaTrack track, byte[] buffer, int length, ReadOnlySpan<byte> fec, DateTime arrival)
        {
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            UlpfecReceiver receiver;
            lock (_sync)
                _fecs.TryGetValue(ssrc, out receiver);
            byte[] recovered = null;
            int recoveredLength = 0;
            if (receiver != null)
            {
                recovered = ArrayPool<byte>.Shared.Rent(1500);
                recoveredLength = receiver.Recover(fec, ssrc, recovered);
            }
            try
            {
                OnMedia(track, buffer, length, arrival, deliver: false, origin: Origin.Fec);
                if (recoveredLength > 0 && track.GetFormat(recovered[1] & 0x7F) != null)
                {
                    Interlocked.Increment(ref _fecRecovered);
                    OnMedia(track, recovered, recoveredLength, arrival, deliver: true, kept: true, origin: Origin.Recovered);
                }
            }
            finally
            {
                if (recovered != null)
                    ArrayPool<byte>.Shared.Return(recovered);
            }
        }

        // of a RED packet of audio of a redundant block: of the packet before it missing - one lost of the last arrived - that
        // packet, of the block, of the header of this one, its sequence number one less and its timestamp the block's
        private void OnRedundancy(MediaTrack track, byte[] buffer, int headerLength, ReadOnlySpan<byte> block, int payloadType, int timestampOffset, DateTime arrival)
        {
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
            bool missing;
            lock (_sync)
                missing = _redLast.TryGetValue(ssrc, out ushort last) && (ushort)(sequence - last) == 2;
            if (!missing || track.GetFormat(payloadType) == null || block.Length == 0)
                return;
            byte[] recovered = ArrayPool<byte>.Shared.Rent(headerLength + block.Length);
            try
            {
                Buffer.BlockCopy(buffer, 0, recovered, 0, headerLength);
                recovered[0] &= 0xDF;
                recovered[1] = (byte)payloadType;
                BinaryPrimitives.WriteUInt16BigEndian(recovered.AsSpan(2), unchecked((ushort)(sequence - 1)));
                BinaryPrimitives.WriteUInt32BigEndian(recovered.AsSpan(4), unchecked(BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4)) - (uint)timestampOffset));
                block.CopyTo(recovered.AsSpan(headerLength));
                Interlocked.Increment(ref _redRecovered);
                OnMedia(track, recovered, headerLength + block.Length, arrival, deliver: true, origin: Origin.Recovered);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(recovered);
            }
        }

        // of a media packet of a track, at the start of the buffer: its statistics, NACKs, FEC store, order and event; of one
        // not to be handed up - of FEC, of a sequence number of the source - its sequence number taken alone; of one kept, of
        // FEC's own recovery, not kept again
        private enum Origin { Received, Retransmitted, Fec, Recovered }

        private void OnMedia(MediaTrack track, byte[] buffer, int length, DateTime arrival, bool deliver, bool kept = false, Origin origin = Origin.Received)
        {
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
            uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4));
            var format = deliver ? track.GetFormat(buffer[1] & 0x7F) : null;
            int clockRate = format?.ClockRate ?? (track.Formats.Count > 0 ? track.Formats[0].ClockRate : 90000);
            ReorderBuffer reordered = null;
            UlpfecReceiver fec = null;
            lock (_sync)
            {
                if (!_statistics.TryGetValue(ssrc, out var statistics))
                {
                    // of a peer that sends of ever more sources, the rest dropped: each is of state kept for good
                    if (_statistics.Count >= RtpDemux.MaxBindings)
                        return;
                    statistics = new ReceptionStatistics();
                    _statistics[ssrc] = statistics;
                    _inbound[ssrc] = new InboundCounters { Track = track, ClockRate = clockRate };
                    lock (track._ssrcs)
                        track._ssrcs.Add(ssrc);
                    // of video of NACK negotiated, its losses asked for again (RFC 4585 6.2.1)
                    if (track.Kind == "video" && track.Formats.Any(f => f.Feedback.Contains("nack")))
                        _nacks[ssrc] = new NackGenerator(ssrc);
                    if (track.UlpfecPayloadType >= 0)
                        _fecs[ssrc] = new UlpfecReceiver();
                    if (_options.ReorderDelay > TimeSpan.Zero)
                    {
                        var reorder = new ReorderBuffer(ReorderBuffer.Ticks(_options.ReorderDelay), _deliver ??= Deliver);
                        _reorders[ssrc] = reorder;
                        _reorderList = _reorderList.Concat(new[] { reorder }).ToArray();
                    }
                }
                statistics.RecordPacket(sequence, timestamp, clockRate);
                if (_inbound.TryGetValue(ssrc, out var counters))
                {
                    if (origin == Origin.Fec)
                    {
                        counters.Fec++;
                    }
                    else
                    {
                        counters.Packets++;
                        counters.Bytes += Math.Max(0, length - HeaderLength(buffer, length));
                        counters.LastArrival = arrival;
                        if (origin == Origin.Retransmitted)
                            counters.Retransmitted++;
                        else if (origin == Origin.Recovered)
                            counters.Recovered++;
                    }
                }
                if (_nacks.TryGetValue(ssrc, out var nacks))
                    nacks.Received(sequence);
                if (deliver && !kept)
                    _fecs.TryGetValue(ssrc, out fec);
                if (track.RedPayloadType >= 0 && track.Kind == "audio")
                    _redLast[ssrc] = sequence;
                _reorders.TryGetValue(ssrc, out reordered);
            }
            fec?.Add(sequence, buffer.AsSpan(0, length));
            if (reordered != null)
            {
                // in order, of its own copy of what is held
                reordered.Insert(track, sequence, deliver ? buffer : null, length, arrival, System.Diagnostics.Stopwatch.GetTimestamp());
                return;
            }
            if (deliver)
                Deliver(track, buffer, length, arrival);
        }

        // of the peer's report blocks of the tracks that send: what it says of each, and the round trip of it (RFC 3550 6.4.1:
        // of the arrival less the sender report's time, less the delay since it, of units of 1/65536 s)
        private void OnReportBlocks(List<(uint Reporter, ReportBlock Block)> blocks, DateTime arrival)
        {
            if (blocks.Count == 0)
                return;
            uint now = (uint)((ulong)((arrival - NtpEpoch).TotalSeconds * 65536.0) & 0xFFFFFFFF);
            foreach (var (_, block) in blocks)
            {
                var track = SendingTrackOf(block.SSRC, out var sender);
                if (track == null)
                    continue;
                lock (sender)
                {
                    sender.RemoteReport = block;
                    if (block.LastSenderReport != 0)
                    {
                        uint rtt = unchecked(now - block.LastSenderReport - block.DelaySinceLastSenderReport);
                        if (rtt < 65536 * 60)
                        {
                            sender.RoundTripTime = TimeSpan.FromSeconds(rtt / 65536.0);
                            Interlocked.Exchange(ref _roundTripTicks, Math.Max(1, sender.RoundTripTime.Value.Ticks));
                        }
                    }
                }
            }
        }

        private static readonly DateTime NtpEpoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// What it did, as of now: of the transport, of each source received and each track that sends, and of each data
        /// channel (<see cref="PeerConnectionStats"/>). A snapshot of its own, made of each call.
        /// </summary>
        public PeerConnectionStats GetStats()
        {
            var stats = new PeerConnectionStats
            {
                Timestamp = DateTime.UtcNow,
                State = State,
                EstimatedBitrate = EstimatedBitrate,
                PacedPackets = PacedPackets,
            };
            var pair = _agent?.SelectedPair;
            stats.LocalCandidate = pair?.Local?.ToString();
            stats.RemoteCandidate = pair?.Remote?.ToString();

            var inbound = new List<InboundRtpStats>();
            var sending = new List<MediaTrack>();
            lock (_sync)
            {
                foreach (var source in _inbound)
                {
                    var c = source.Value;
                    _nacks.TryGetValue(source.Key, out var nacks);
                    inbound.Add(new InboundRtpStats
                    {
                        Track = c.Track,
                        Ssrc = source.Key,
                        Rid = c.Track.RidOf(source.Key),
                        PacketsReceived = c.Packets,
                        BytesReceived = c.Bytes,
                        PacketsLost = c.Report.HasData ? c.Report.CumulativeLost : 0,
                        Jitter = c.Report.HasData && c.ClockRate > 0 ? TimeSpan.FromSeconds(c.Report.Jitter / (double)c.ClockRate) : TimeSpan.Zero,
                        NacksSent = nacks?.Sent ?? 0,
                        RetransmittedPacketsReceived = c.Retransmitted,
                        FecPacketsReceived = c.Fec,
                        PacketsRecovered = c.Recovered,
                        LastPacketReceived = c.Packets > 0 ? c.LastArrival : (DateTime?)null,
                    });
                }
                sending.AddRange(_tracks.Where(t => t.Sender != null));
            }
            stats.Inbound = inbound;

            var outbound = new List<OutboundRtpStats>();
            foreach (var track in sending)
            for (int s = 0; s < track.SenderCount; s++)
            {
                var sender = track.SenderAt(s);
                if (!sender.HasSent)
                    continue;
                lock (sender)
                {
                    var report = sender.RemoteReport;
                    int clockRate = track.Formats.Count > 0 ? track.Formats[0].ClockRate : 90000;
                    outbound.Add(new OutboundRtpStats
                    {
                        Track = track,
                        Rid = track.SendLayers.Length > 0 ? track.SendLayers[s].Rid : null,
                        Ssrc = sender.Ssrc,
                        RtxSsrc = sender.RtxSsrc,
                        PacketsSent = sender.PacketCount,
                        BytesSent = sender.OctetCount,
                        RetransmittedPacketsSent = Interlocked.Read(ref sender.Retransmitted),
                        NacksReceived = Interlocked.Read(ref sender.NacksReceived),
                        PliCount = Interlocked.Read(ref sender.Plis),
                        FirCount = Interlocked.Read(ref sender.Firs),
                        RemotePacketsLost = report.CumulativeLost,
                        RemoteFractionLost = report.FractionLost / 256.0,
                        RemoteJitter = TimeSpan.FromSeconds(report.Jitter / (double)clockRate),
                        RoundTripTime = sender.RoundTripTime,
                    });
                    if (sender.RoundTripTime.HasValue)
                        stats.RoundTripTime = sender.RoundTripTime;
                }
            }
            stats.Outbound = outbound;

            var channels = _channels;
            if (channels != null)
            {
                stats.DataChannels = channels.Channels.Select(c => new DataChannelStats
                {
                    Label = c.Label,
                    Id = c.Id,
                    State = c.State.ToString(),
                    MessagesSent = c.MessagesSent,
                    BytesSent = c.BytesSent,
                    MessagesReceived = c.MessagesReceived,
                    BytesReceived = c.BytesReceived,
                }).ToList();
            }
            return stats;
        }

        // of the tracks that send: a NACK answered of the packets kept, a PLI or FIR told of (RFC 4585 6.2.1, 6.3.1; RFC 5104 4.3.1)
        private void OnFeedback(byte[] buffer, int length)
        {
            for (int at = 0, size; (size = RTCPUtilities.GetPacketLength(buffer.AsSpan(0, length), at)) > 0; at += size)
            {
                if (size < 12)
                    continue;
                int type = buffer[at + 1];
                int format = buffer[at] & 0x1F;
                uint mediaSsrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(at + 8));
                if (type == PacketType.PayloadFeedback && format == 1)
                {
                    RequestedKeyFrame(mediaSsrc, fir: false);
                }
                else if (type == PacketType.PayloadFeedback && format == 15 && size >= 20 && buffer[at + 12] == (byte)'R' && buffer[at + 13] == (byte)'E'
                    && buffer[at + 14] == (byte)'M' && buffer[at + 15] == (byte)'B')
                {
                    // REMB: of 6 bits of exponent and 18 of mantissa, the bitrate the peer asks for
                    int exponent = buffer[at + 17] >> 2;
                    long mantissa = ((buffer[at + 17] & 0x03) << 16) | (buffer[at + 18] << 8) | buffer[at + 19];
                    _estimator.OnRemb(exponent > 40 ? long.MaxValue : mantissa << exponent);
                    if (_estimator.Changed)
                        EstimateChanged();
                }
                else if (type == PacketType.PayloadFeedback && format == 4)
                {
                    // a Full Intra Request: of each of its entries, the source it asks of
                    for (int entry = at + 12; entry + 8 <= at + size; entry += 8)
                        RequestedKeyFrame(BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(entry)), fir: true);
                }
                else if (type == PacketType.TransportFeedback && format == TransportFeedback.Format)
                {
                    // of the packets sent, when they arrived: the estimate of them, and the pace of it
                    if (_estimator.OnFeedback(buffer.AsSpan(at, size), TransportFeedback.NowMicroseconds()) && _estimator.Changed)
                        EstimateChanged();
                }
                else if (type == PacketType.TransportFeedback && format == 1)
                {
                    // a generic NACK: of each entry, a packet's sequence number, and a bit of each of the 16 after it
                    var track = SendingTrackOf(mediaSsrc, out var source);
                    if (track == null)
                        continue;
                    Interlocked.Increment(ref source.NacksReceived);
                    // of a packet's NACK, the first of its sequence numbers alone: more is not a lossy path's
                    int asked = 0;
                    for (int entry = at + 12; entry + 4 <= at + size && asked < MaxNackedPerPacket; entry += 4)
                    {
                        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(entry));
                        ushort following = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(entry + 2));
                        Retransmit(track, source, sequence);
                        asked++;
                        for (int bit = 0; bit < 16 && asked < MaxNackedPerPacket; bit++)
                        {
                            if ((following & (1 << bit)) != 0)
                            {
                                Retransmit(track, source, unchecked((ushort)(sequence + bit + 1)));
                                asked++;
                            }
                        }
                    }
                }
            }
        }

        // of a reorder buffer, a packet handed up, in order; of the tests too
        internal void Deliver(MediaTrack track, byte[] buffer, int length, DateTime arrival)
        {
            var packet = (Interlocked.Exchange(ref _rtpPacket, null) ?? new RtpPacketEventArgs()).Set(track, track.GetFormat(buffer[1] & 0x7F), buffer, length, arrival);
            packet.Rid = track.RidOf(packet.Ssrc);
            // of audio, its level (RFC 6464: of -dBov, of 0 to 127, and voice activity); of video, its orientation's rotation
            var demux = _demux;
            if (demux.AudioLevelExtensionId != 0 && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.AudioLevelExtensionId, out var level) && level.Length >= 1)
            {
                packet.AudioLevel = level[0] & 0x7F;
                packet.VoiceActivity = (level[0] & 0x80) != 0;
            }
            else
            {
                packet.AudioLevel = null;
                packet.VoiceActivity = null;
            }
            packet.VideoRotation = demux.VideoOrientationExtensionId != 0 && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.VideoOrientationExtensionId, out var orientation) && orientation.Length >= 1
                ? (orientation[0] & 0x03) * 90 : (int?)null;
            try
            {
                RtpPacketReceived?.Invoke(this, packet);
                var frames = FrameReceived;
                if (frames != null && packet.Format != null)
                    DeliverFrame(packet, frames);
            }
            finally
            {
                _rtpPacket = packet;
            }
        }

        // of FrameReceived: of its source's depacketizer - made of the payload type's codec, of Depacketizers - each frame it
        // makes whole; of one dropped, a key frame asked for of a video track
        private void DeliverFrame(RtpPacketEventArgs packet, EventHandler<EncodedFrameEventArgs> handler)
        {
            // of no lambda of each packet: one of this would be a delegate a packet
            if (!_frameSources.TryGetValue(packet.Ssrc, out var source))
                source = _frameSources.GetOrAdd(packet.Ssrc, new FrameSource(this));
            if (source.Depacketizer == null || source.PayloadType != packet.PayloadType)
            {
                source.PayloadType = packet.PayloadType;
                source.Depacketizer = _options.Depacketizers.TryGetValue(packet.Format.Name, out var create) ? create(packet.Format) : null;
            }
            if (source.Depacketizer == null)
                return;
            source.Packet = packet;
            source.Handler = handler;
            try
            {
                // of an extension of the packet, to a depacketizer that reads one: its profile, then its data (RFC 3550 5.3.1)
                var buffer = packet.Buffer;
                if ((buffer[0] & 0x10) != 0 && source.Depacketizer is IRTPHeaderExtensionReader reader)
                {
                    int at = 12 + 4 * (buffer[0] & 0x0F);
                    if (at + 4 <= packet.PayloadOffset)
                        reader.ReadHeaderExtension(BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(at)), buffer.AsSpan(at + 4, packet.PayloadOffset - at - 4));
                }
                source.Depacketizer.Depacketize(new ReadOnlySpan<byte>(buffer, packet.PayloadOffset, packet.PayloadCount), packet.SequenceNumber, packet.Timestamp, packet.Marker, source);
            }
            finally
            {
                source.Packet = null;
                source.Handler = null;
            }
        }

        // of the reorder buffers, the gaps waited for long enough given up on
        private void TickReorders()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var reorder in _reorderList)
            {
                try
                {
                    reorder.Tick(now);
                }
                catch (Exception ex)
                {
                    Trace($"A packet's handler failed: {ex.Message}");
                }
            }
        }

        // of an RTX packet, the packet it retransmits, in place: of its length; 0 of none, or of a source not known
        private static int Unwrap(RtpDemux demux, MediaTrack track, byte[] buffer, int length, int apt)
        {
            uint rtxSsrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            // of simulcast, the layer its repaired RID names (RFC 8852 3.4), as no "a=ssrc-group" is
            ReadOnlySpan<byte> repairedRid = default;
            if (demux.RepairedRidExtensionId != 0 && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.RepairedRidExtensionId, out var repaired))
                repairedRid = repaired;
            uint media;
            if (track.Layers.Length > 0 ? !track.TryGetRepaired(rtxSsrc, repairedRid, out media) : !demux.TryGetMediaOfRtx(rtxSsrc, out media))
            {
                // of a track of one source alone, that one
                lock (track._ssrcs)
                {
                    if (track._ssrcs.Count != 1)
                        return 0;
                    media = track._ssrcs[0];
                }
            }
            var packet = buffer.AsSpan(0, length);
            int at = 12 + 4 * (packet[0] & 0x0F);
            if ((packet[0] & 0x10) != 0 && length >= at + 4)
                at += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at + 2));
            int end = (packet[0] & 0x20) != 0 ? length - packet[length - 1] : length;
            if (end - at <= 2)
                return 0;
            ushort original = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at));
            Buffer.BlockCopy(buffer, at + 2, buffer, at, end - at - 2);
            // its padding gone with it
            buffer[0] &= 0xDF;
            buffer[1] = (byte)((buffer[1] & 0x80) | apt);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), original);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8), media);
            return end - 2;
        }

        // of the estimate changed: the pace of it, and the event
        private void EstimateChanged()
        {
            long estimate = _estimator.Estimate;
            var pacer = _pacer;
            if (pacer != null)
                pacer.Rate = (long)(estimate * PacingFactor);
            BitrateEstimateChanged?.Invoke(this, estimate);
        }

        private MediaTrack SendingTrackOf(uint ssrc) => SendingTrackOf(ssrc, out _);

        // the track of a source that sends, of its layers too, and the source
        private MediaTrack SendingTrackOf(uint ssrc, out RtpSender sender)
        {
            lock (_sync)
            {
                foreach (var track in _tracks)
                {
                    for (int i = 0; i < track.SenderCount; i++)
                    {
                        sender = track.SenderAt(i);
                        if (sender.Ssrc == ssrc)
                            return track;
                    }
                }
                sender = null;
                return null;
            }
        }

        private void RequestedKeyFrame(uint ssrc, bool fir)
        {
            var track = SendingTrackOf(ssrc, out var source);
            if (track == null || !track.IsSending)
                return;
            if (fir)
                Interlocked.Increment(ref source.Firs);
            else
                Interlocked.Increment(ref source.Plis);
            // of a peer that asks again and again - a FIR of a hundred entries - once of a tenth of a second
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Interlocked.Read(ref track.KeyFrameRequestedAt);
            if (last != 0 && now - last < System.Diagnostics.Stopwatch.Frequency / 10)
                return;
            Interlocked.Exchange(ref track.KeyFrameRequestedAt, now);
            KeyFrameRequested?.Invoke(this, track);
        }

        // the packet as it went, protected as it was: of the same index of SRTP, the same bytes
        // the sequence numbers of one NACK packet acted on at most
        private const int MaxNackedPerPacket = 64;

        private void Retransmit(MediaTrack track, RtpSender sender, ushort sequence) => Retransmit(track, sender, sequence, false);

        // of a probe: of RTX alone, its own transport-wide sequence number of it, of no budget; the bytes sent, 0 of none
        private int Retransmit(MediaTrack track, RtpSender sender, ushort sequence, bool probe)
        {
            var srtp = _srtp;
            if (srtp == null)
                return 0;
            byte[] packet;
            int length;
            int transportSequence = -1;
            // copied under the source's lock into a buffer of the pool, sent out of it: the packets it numbers are not to wait
            // for these
            lock (sender)
            {
                byte[] kept;
                bool isProtected;
                ReadOnlyMemory<byte> shared;
                if (!(probe ? sender.TryProbe(sequence, out kept, out length, out isProtected, out shared) : sender.TryRetransmit(sequence, out kept, out length, out isProtected, out shared)))
                    return 0;
                // a packet as it went, of its transport-wide sequence number and SRTP index of then: no probe
                if (isProtected && probe)
                    return 0;
                if (isProtected)
                {
                    // as it went
                    packet = ArrayPool<byte>.Shared.Rent(SendRoom + length + IceAgent.SendTail);
                    Buffer.BlockCopy(kept, 0, packet, SendRoom, length);
                }
                else
                {
                    // of RTX (RFC 4588 4): of its own source and sequence numbers, of a payload of the original sequence
                    // number and the original payload; of a transport-wide sequence number of its own
                    int rtxPayloadType = track.RtxOf(kept[1] & 0x7F);
                    if (rtxPayloadType < 0)
                        return 0;
                    int at = 12 + 4 * (kept[0] & 0x0F);
                    if ((kept[0] & 0x10) != 0)
                        at += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(kept.AsSpan(at + 2));
                    // of a layer of simulcast, of the repaired RID of the layer
                    var extensions = track.Extensions;
                    foreach (var layer in track.SendLayers)
                    {
                        if (layer.Sender == sender)
                            extensions = layer.RtxExtensions;
                    }
                    int headerLength = RtpHeaderLength + extensions.Length;
                    // the payload as it went: of the packet kept, or of one many connections keep
                    ReadOnlySpan<byte> original = shared.IsEmpty ? kept.AsSpan(at, length - at) : shared.Span;
                    int rtxLength = headerLength + 2 + original.Length;
                    packet = ArrayPool<byte>.Shared.Rent(SendRoom + srtp.CalculateRequiredSrtpPayloadLength(rtxLength) + IceAgent.SendTail);
                    var header = packet.AsSpan(SendRoom, headerLength);
                    header[0] = (byte)(extensions.Length != 0 ? 0x90 : 0x80);
                    header[1] = (byte)((kept[1] & 0x80) | rtxPayloadType);
                    BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2), sender.NextRtxSequence);
                    kept.AsSpan(4, 4).CopyTo(header.Slice(4));
                    BinaryPrimitives.WriteUInt32BigEndian(header.Slice(8), sender.RtxSsrc);
                    transportSequence = extensions.TransportSequenceId != 0 ? NextTransportSequence() : -1;
                    if (extensions.Length != 0)
                        extensions.Write(header.Slice(RtpHeaderLength), (ushort)Math.Max(0, transportSequence));
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(SendRoom + headerLength), sequence);
                    original.CopyTo(packet.AsSpan(SendRoom + headerLength + 2));
                    if (ProtectRtpInRoom(srtp, packet, rtxLength, out length) != 0)
                    {
                        ArrayPool<byte>.Shared.Return(packet);
                        return 0;
                    }
                    sender.NextRtxSequence = unchecked((ushort)(sender.NextRtxSequence + 1));
                    if (!probe)
                        Interlocked.Increment(ref _rtxSent);
                }
            }
            try
            {
                _agent.SendInPlace(packet, SendRoom, length);
                if (probe)
                    Interlocked.Increment(ref _probesSent);
                else
                    Interlocked.Increment(ref sender.Retransmitted);
                if (transportSequence >= 0)
                    _estimator.Sent((ushort)transportSequence, length, TransportFeedback.NowMicroseconds());
                return length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(packet);
            }
        }

        // of the tests: the packets sent of probes
        internal int _probesSent;

        // 1 while a probe runs: one at a time
        private int _probing;

        // how often a probe tops what is sent up to its rate: of Windows, its timers' 15.6 ms whatever is asked
        private const int ProbeTickMilliseconds = 5;

        /// <summary>
        /// Probes whether the path takes <paramref name="bitrate"/>, of bits each second: for <paramref name="duration"/>, what
        /// a track of video sends is topped up to it of copies of its recent packets of RTX - which the peer drops, as packets
        /// it has, as browsers' probes are - then, once the peer's transport-wide feedback of them has come, of a rate that
        /// arrived of no queue building and of no more than 2% lost, <see cref="EstimatedBitrate"/> rises to it at once
        /// (raising <see cref="BitrateEstimateChanged"/>), rather than of 8% a second, and is kept, as of a sender that sends
        /// less than it may: of a source of a rate of its own - a camera's stream - what tells it can send a better one. The
        /// rate the path was found to take, of bits each second; 0 of none: of overuse or losses, of a probe running already,
        /// of no transport-wide feedback nor RTX negotiated of a track of video that sends, or of nothing of it sent of late to
        /// copy.
        /// </summary>
        public async Task<long> ProbeAsync(long bitrate, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            if (bitrate <= 0 || duration <= TimeSpan.Zero || _closed || _srtp == null)
                return 0;
            MediaTrack track = null;
            lock (_sync)
            {
                foreach (var t in _tracks)
                {
                    if (t.Kind == "video" && t.IsSending && t.Sender != null && t.Rtx.Length > 0 && t.Extensions.TransportSequenceId != 0)
                    {
                        track = t;
                        break;
                    }
                }
            }
            if (track == null || Interlocked.CompareExchange(ref _probing, 1, 0) != 0)
                return 0;
            try
            {
                var sender = track.Sender;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                long sentBytes = 0;
                uint mediaOctets;
                lock (sender)
                    mediaOctets = sender.OctetCount;
                _estimator.BeginProbe(TransportFeedback.NowMicroseconds());
                // of the last packets sent, the newest first, round and round: of the 64 last, as a key frame's are many
                int back = 0;
                while (!_closed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double elapsed = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - start) / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= duration.TotalSeconds)
                        break;
                    // what is due of the rate, less what the media sent of it (its payloads; their headers are a few percent) and
                    //  what the probe did
                    long media;
                    ushort next;
                    lock (sender)
                    {
                        media = unchecked((uint)(sender.OctetCount - mediaOctets));
                        next = sender.NextSequence;
                    }
                    long due = (long)(bitrate * elapsed / 8) - media - sentBytes;
                    int misses = 0;
                    while (due > 0 && misses < 64)
                    {
                        int sent = Retransmit(track, sender, unchecked((ushort)(next - 1 - back)), true);
                        back = (back + 1) % 64;
                        if (sent == 0)
                        {
                            misses++;
                            continue;
                        }
                        misses = 0;
                        sentBytes += sent;
                        due -= sent;
                    }
                    if (misses >= 64 && sentBytes == 0 && elapsed > 0.5)
                        break; // nothing of late to copy
                    await Task.Delay(ProbeTickMilliseconds, cancellationToken).ConfigureAwait(false);
                }
                _estimator.ProbeSent(TransportFeedback.NowMicroseconds());
                // of nothing copied - of no video of late - no probe: what arrived of the rest tells nothing of the rate
                if (sentBytes == 0)
                {
                    _estimator.EndProbe(0);
                    Trace("Probe: nothing of the video of late to copy.");
                    return 0;
                }
                // the feedback of the last of them: of the peer's 50 ms of feedback, and of a round trip
                await Task.Delay(TimeSpan.FromMilliseconds(150) + TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerSecond, Interlocked.Read(ref _roundTripTicks)) * 3 / 2), cancellationToken).ConfigureAwait(false);
                long rate = _estimator.EndProbe(bitrate);
                if (_options.Trace != null)
                    Trace($"Probe of {bitrate / 1000} kbit/s: {sentBytes} bytes of copies sent, {unchecked((uint)(sender.OctetCount - mediaOctets))} of media; the path took {rate / 1000} kbit/s, the estimate {_estimator.Estimate / 1000} kbit/s.");
                if (_estimator.Changed)
                    EstimateChanged();
                return rate;
            }
            catch
            {
                // of a cancellation: ended, of nothing taken of it
                _estimator.EndProbe(0);
                throw;
            }
            finally
            {
                Volatile.Write(ref _probing, 0);
            }
        }

        // of the tests and the browser check: the retransmissions sent of RTX
        internal int _rtxSent;

        #endregion // Receiving

        #region Sending

        private const int RtpHeaderLength = 12;

        // the bytes before each packet of SRTP and SRTCP sent: of a relay of a TURN server of the process, its header written
        //  there and the packet sent where it is (IceAgent.SendInPlace), of no copy of it. Of .NET 8 and later, SRTP protects
        //  a packet where it is, of spans; before, SharpSRTP's arrays are of their start, of no room - the relay's of a copy
#if NET8_0_OR_GREATER
        private const int SendRoom = IceAgent.SendRoom;

        private static int ProtectRtpInRoom(ISrtpContext srtp, byte[] buffer, int length, out int protectedLength)
            => srtp.ProtectRtp(new ReadOnlySpan<byte>(buffer, SendRoom, length), buffer.AsSpan(SendRoom), out protectedLength);

        private static int ProtectRtcpInRoom(ISrtpContext srtp, byte[] buffer, int length, out int protectedLength)
            => srtp.ProtectRtcp(new ReadOnlySpan<byte>(buffer, SendRoom, length), buffer.AsSpan(SendRoom), out protectedLength);
#else
        private const int SendRoom = 0;

        private static int ProtectRtpInRoom(ISrtpContext srtp, byte[] buffer, int length, out int protectedLength)
            => srtp.ProtectRtp(buffer, length, out protectedLength);

        private static int ProtectRtcpInRoom(ISrtpContext srtp, byte[] buffer, int length, out int protectedLength)
            => srtp.ProtectRtcp(buffer, length, out protectedLength);
#endif

        /// <summary>
        /// Sends a payload of a track: of an RTP header of its source, of its next sequence number, the timestamp, marker and
        /// payload type given - one of the formats the answer took - protected by SRTP into a buffer of a pool. False of none
        /// sent: of no DTLS keys yet, of a track not negotiated to send - rejected, or of a direction that does not send - of
        /// a payload type not taken, or of the connection ended. The payload is the caller's again once it returns.
        /// </summary>
        public bool SendRtp(MediaTrack track, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
            => SendParts(track, null, payload, ReadOnlySpan<byte>.Empty, timestamp, marker, payloadType);

        /// <summary>
        /// Sends a payload of a layer of a track of simulcast, of its RID: as <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte},
        /// uint, bool, int)"/>, of the layer's source, its packets of its RID. False of a layer the peer does not take too.
        /// </summary>
        public bool SendRtp(MediaTrack track, string rid, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            return rid != null && SendParts(track, rid, payload, ReadOnlySpan<byte>.Empty, timestamp, marker, payloadType);
        }

        // a payload of two parts, one after the other - of a packetizer, its payload format's header and the frame's data -
        //  copied straight into the packet: of a RID of null, of the track's source, or of a layer's, its first
        private bool SendParts(MediaTrack track, string rid, ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, bool marker, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            var layers = track.SendLayers;
            if (rid == null)
            {
                return layers.Length > 0
                    ? Send(track, layers[0].Sender, layers[0].Extensions, header, data, timestamp, marker, payloadType)
                    : Send(track, track.Sender, track.Extensions, header, data, timestamp, marker, payloadType);
            }
            foreach (var layer in layers)
            {
                if (layer.Rid == rid)
                    return layer.Active && Send(track, layer.Sender, layer.Extensions, header, data, timestamp, marker, payloadType);
            }
            return false;
        }

        /// <inheritdoc cref="SendRtp(MediaTrack, string, ReadOnlySpan{byte}, uint, bool, int)"/>
        public bool SendRtp(MediaTrack track, string rid, byte[] payload, int offset, int count, uint timestamp, bool marker, int payloadType)
            => SendRtp(track, rid, new ReadOnlySpan<byte>(payload, offset, count), timestamp, marker, payloadType);

        // of a source of a track, of the extensions of its packets: the payload of its two parts
        private bool Send(MediaTrack track, RtpSender sender, RtpExtensions extensions, ReadOnlySpan<byte> payloadHeader, ReadOnlySpan<byte> data, uint timestamp, bool marker, int payloadType)
        {
            var srtp = _srtp;
            if (sender == null || srtp == null || _closed || !track.IsSending || State == PeerConnectionState.Failed)
                return false;
            var format = track.GetFormat(payloadType);
            if (format == null)
                return false;

            int headerLength = RtpHeaderLength + extensions.Length;
            int payloadLength = payloadHeader.Length + data.Length;
            int length = headerLength + payloadLength;
            var pacer = _pacer;
            int size = SendRoom + srtp.CalculateRequiredSrtpPayloadLength(length) + IceAgent.SendTail;
            byte[] buffer = pacer != null ? pacer.Rent(size) : ArrayPool<byte>.Shared.Rent(size);
            bool paced = false;
            try
            {
                // numbered and protected in one order, as SRTP's index of the source follows its sequence numbers
                lock (sender)
                {
                    ushort sequence = sender.NextSequence;
                    var header = buffer.AsSpan(SendRoom, headerLength);
                    header[0] = (byte)(extensions.Length != 0 ? 0x90 : 0x80);
                    header[1] = (byte)((marker ? 0x80 : 0) | (payloadType & 0x7F));
                    BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2), sequence);
                    BinaryPrimitives.WriteUInt32BigEndian(header.Slice(4), timestamp);
                    BinaryPrimitives.WriteUInt32BigEndian(header.Slice(8), sender.Ssrc);
                    int transportSequence = extensions.TransportSequenceId != 0 ? NextTransportSequence() : -1;
                    if (extensions.Length != 0)
                        extensions.Write(header.Slice(RtpHeaderLength), (ushort)Math.Max(0, transportSequence));
                    payloadHeader.CopyTo(buffer.AsSpan(SendRoom + headerLength));
                    data.CopyTo(buffer.AsSpan(SendRoom + headerLength + payloadHeader.Length));
                    // of the packet, its payload whole: before SRTP protects it in place
                    ReadOnlySpan<byte> payload = buffer.AsSpan(SendRoom + headerLength, payloadLength);
                    // of RTX negotiated of its format, its payload kept to be sent again of RTX - of one copy of the senders of the
                    //  thread that send the same; else as SRTP protects it
                    bool rtx = track.RtxOf(payloadType) >= 0;
                    if (rtx)
                        sender.Remember(sequence, header[1], timestamp, payload);
                    if (ProtectRtpInRoom(srtp, buffer, length, out int protectedLength) != 0)
                        return false;
                    sender.NextSequence = unchecked((ushort)(sequence + 1));
                    sender.Sent(timestamp, payload.Length, format.ClockRate);
                    // of no NACK negotiated of its format - of audio, as a rule: Opus has its FEC - none can ask for it again, so it
                    //  is not kept: of each viewer of a server, a history of seconds of audio for nothing
                    if (!rtx && format.Feedback.Contains("nack"))
                        sender.Remember(sequence, buffer, protectedLength, true, SendRoom);
                    if (DropOutgoing?.Invoke(sequence) == true)
                        return true;
                    // of video of the transport-wide sequence number, paced: the buffer the pacer's from now; of a source of a
                    //  rate of its own, of none negotiated too, of the pacer's threads at its rate - of a server of many viewers,
                    //  the sends of each packet to each of them not of the thread of the stream, which fell behind of them
                    if (pacer != null && track.Kind == "video" && (transportSequence >= 0 || _options.PaceAtSourceRate))
                    {
                        paced = true;
                        return pacer.Send(buffer, protectedLength, transportSequence);
                    }
                    // of audio, of the pacer's thread too, first: a stream of many viewers sends of the pacers' threads, not of one
                    if (pacer != null && track.Kind == "audio")
                    {
                        paced = true;
                        return pacer.SendFirst(buffer, protectedLength, transportSequence);
                    }
                    bool sent = _agent.SendInPlace(buffer, SendRoom, protectedLength);
                    if (transportSequence >= 0)
                        _estimator.Sent((ushort)transportSequence, protectedLength, TransportFeedback.NowMicroseconds());
                    return sent;
                }
            }
            finally
            {
                if (!paced)
                {
                    if (pacer != null)
                        pacer.Return(buffer);
                    else
                        ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        // the transport-wide sequence number of the next packet of any track (draft-holmer-rmcat-transport-wide-cc-extensions)
        private int _transportSequence;

        private ushort NextTransportSequence() => unchecked((ushort)Interlocked.Increment(ref _transportSequence));

        /// <inheritdoc cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>
        public bool SendRtp(MediaTrack track, byte[] payload, int offset, int count, uint timestamp, bool marker, int payloadType)
            => SendRtp(track, new ReadOnlySpan<byte>(payload, offset, count), timestamp, marker, payloadType);

        /// <summary>
        /// Sends an encoded frame of a track, at its RTP timestamp, of the payload type given - one of the formats the answer
        /// took: of H.264, H.265 and H.266 an access unit of Annex B, of AV1 a temporal unit of OBUs, of VP9 a frame or a
        /// superframe, of VP8 a frame, each in as many packets as it takes, the last marked; of Opus, G.711 and G.722 a frame, a
        /// packet - of SharpRTP's packetizers, at first. False of a packet
        /// of it not sent, as <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>, or of a payload type
        /// not of the track. Of one thread at a time a track: the frame is the caller's again once it returns.
        /// </summary>
        /// <exception cref="NotSupportedException">Of the format of a codec of no packetizer of <see cref="PeerConnectionOptions.Packetizers"/>.</exception>
        public bool SendFrame(MediaTrack track, ReadOnlySpan<byte> frame, uint timestamp, int payloadType)
            => SendFrame(track, null, frame, timestamp, payloadType);

        /// <summary>
        /// Sends an encoded frame of a layer of a track of simulcast, of its RID: as <see cref="SendFrame(MediaTrack,
        /// ReadOnlySpan{byte}, uint, int)"/>, of the layer's source. Of a RID of null, of the track's.
        /// </summary>
        /// <exception cref="NotSupportedException">Of the format of a codec of no packetizer of <see cref="PeerConnectionOptions.Packetizers"/>.</exception>
        public bool SendFrame(MediaTrack track, string rid, ReadOnlySpan<byte> frame, uint timestamp, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            var format = track.GetFormat(payloadType);
            if (format == null)
                return false;
            var key = (track, rid, payloadType);
            if (!_packetizers.TryGetValue(key, out var writer) || !string.Equals(writer.Codec, format.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (!_options.Packetizers.TryGetValue(format.Name, out var create))
                    throw new NotSupportedException($"No packetizer of {format.Name}: see PeerConnectionOptions.Packetizers");
                writer = new FrameWriter(this, track, rid, payloadType, format.Name, create(format) ?? throw new InvalidOperationException($"The packetizer of {format.Name} made none"));
                _packetizers[key] = writer;
            }
            return writer.Packetizer.Packetize(frame, timestamp, writer);
        }

        // of the tests: a packet sent as lost, of its sequence number, to have the peer ask for it again
        internal Func<ushort, bool> DropOutgoing { get; set; }

        // of the tests and the browser check: a packet received as lost, of its source and sequence number
        internal Func<uint, ushort, bool> DropIncoming { get; set; }

        internal bool SendRtcp(ReadOnlySpan<byte> packet)
        {
            var srtp = _srtp;
            if (srtp == null || _closed)
                return false;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(SendRoom + srtp.CalculateRequiredSrtcpPayloadLength(packet.Length) + IceAgent.SendTail);
            try
            {
                packet.CopyTo(buffer.AsSpan(SendRoom));
                if (ProtectRtcpInRoom(srtp, buffer, packet.Length, out int length) != 0)
                    return false;
                return _agent.SendInPlace(buffer, SendRoom, length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // of each track that sent, a sender report and its CNAME; of none, a receiver report; the blocks of the sources received
        // in the first of them (RFC 3550 6.1, 6.4)
        // the report timer's own, filled again each time rather than made anew: of one report at a time
        private readonly List<ReportBlock> _reportBlocks = new List<ReportBlock>();
        private readonly List<MediaTrack> _reportingTracks = new List<MediaTrack>();
        private readonly SenderReport _senderReport = new SenderReport();
        private readonly ReceiverReport _receiverReport = new ReceiverReport();

        private void SendReports()
        {
            lock (_reportBlocks)
            {
                try
                {
                    var blocks = _reportBlocks;
                    var sending = _reportingTracks;
                    blocks.Clear();
                    sending.Clear();
                    lock (_sync)
                    {
                        foreach (var source in _statistics)
                        {
                            ReportBlock block = source.Value.TakeReport();
                            if (!block.HasData)
                                continue;
                            block.SSRC = source.Key;
                            if (_inbound.TryGetValue(source.Key, out var counters))
                                counters.Report = block;
                            blocks.Add(block);
                        }
                        foreach (var track in _tracks)
                        {
                            if (track.Sender != null && track.IsSending)
                                sending.Add(track);
                        }
                    }
                    if (ReportDelay > TimeSpan.Zero)
                        Thread.Sleep(ReportDelay);

                    // a report and its CNAME end to end, as a compound packet is, of the stack: a sender report of all its blocks at most
                    Span<byte> packet = stackalloc byte[RTCPUtilities.GetSenderReportLength(RTCPUtilities.MaxReportBlocks) + RTCPUtilities.GetSourceDescriptionLength(_cname)];
                    bool reported = false;
                    foreach (var track in sending)
                    for (int s = 0; s < track.SenderCount; s++)
                    {
                        var sender = track.SenderAt(s);
                        var report = _senderReport;
                        lock (sender)
                        {
                            if (!sender.HasSent)
                                continue;
                            report.SSRC = sender.Ssrc;
                            report.NTPTimestamp = SenderReport.ToNTPTimestamp(DateTime.UtcNow);
                            report.RTPTimestamp = sender.TimestampNow();
                            report.PacketCount = sender.PacketCount;
                            report.OctetCount = sender.OctetCount;
                        }
                        report.Reports.Clear();
                        for (int i = 0; !reported && i < blocks.Count && i < RTCPUtilities.MaxReportBlocks; i++)
                            report.Reports.Add(blocks[i]);
                        reported = true;
                        int length = RTCPUtilities.WriteSenderReport(packet, report);
                        length += RTCPUtilities.WriteSourceDescription(packet.Slice(length), sender.Ssrc, _cname);
                        SendRtcp(packet.Slice(0, length));
                    }
                    if (!reported)
                    {
                        var receiverReport = _receiverReport;
                        receiverReport.SSRC = _ssrc;
                        receiverReport.Reports.Clear();
                        for (int i = 0; i < blocks.Count && i < RTCPUtilities.MaxReportBlocks; i++)
                            receiverReport.Reports.Add(blocks[i]);
                        int length = RTCPUtilities.WriteReceiverReport(packet, receiverReport);
                        length += RTCPUtilities.WriteSourceDescription(packet.Slice(length), _ssrc, _cname);
                        SendRtcp(packet.Slice(0, length));
                    }
                }
                catch (Exception ex)
                {
                    Trace($"Report failed: {ex.Message}");
                }
            }
        }

        // of the peer's packets of the transport-wide sequence number, the arrivals since the last: a feedback each 50 ms,
        // after an empty receiver report, as a compound packet begins of one (RFC 3550 6.1); of more than one feedback tells
        // of, several
        private void SendTransportFeedback()
        {
            try
            {
                Span<byte> packet = stackalloc byte[8 + TransportFeedback.MaxLength];
                packet[0] = 0x80;
                packet[1] = 201;
                BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), 1);
                BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(4), _ssrc);
                for (int i = 0, length; i < 8 && (length = _arrivals.Write(packet.Slice(8), _ssrc)) > 0; i++)
                    SendRtcp(packet.Slice(0, 8 + length));

                // of the sources missing packets, a NACK of each, after the same empty report
                long now = TransportFeedback.NowMicroseconds();
                lock (_sync)
                {
                    // of the dictionary's own enumerator: of no allocation each 50 ms
                    foreach (var nacks in _nacks.Values)
                    {
                        if (!Nacking)
                            break;
                        int length = nacks.Write(packet.Slice(8), _ssrc, now);
                        if (length > 0)
                            SendRtcp(packet.Slice(0, 8 + length));
                    }
                }
            }
            catch (Exception ex)
            {
                Trace($"Transport feedback failed: {ex.Message}");
            }
        }

        // of each track that sent, its BYE (RFC 3550 6.6), in a compound packet that begins of a report as each does
        private void SendGoodbyes()
        {
            List<MediaTrack> sending;
            lock (_sync)
                sending = _tracks.Where(t => t.Sender != null).ToList();
            foreach (var track in sending)
            {
                for (int i = 0; i < track.SenderCount; i++)
                {
                    var sender = track.SenderAt(i);
                    if (sender.HasSent)
                        SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = sender.Ssrc }), RTCPUtilities.CreateGoodbye(sender.Ssrc)));
                }
            }
        }

        /// <summary>Asks the senders of a track for a key frame: a Picture Loss Indication of each of its sources (RFC 4585 6.3.1).</summary>
        public bool RequestKeyFrame(MediaTrack track)
        {
            bool sent = false;
            foreach (uint ssrc in track.Ssrcs)
                sent |= SendRtcp(RTCPUtilities.CreatePictureLossIndication(_ssrc, ssrc));
            return sent;
        }

        #endregion // Sending

        private void SetState(PeerConnectionState state)
        {
            lock (_sync)
            {
                if (State == state || State == PeerConnectionState.Closed)
                    return;
                if (State == PeerConnectionState.Failed && state != PeerConnectionState.Closed)
                    return;
                State = state;
            }
            Trace($"State {state}");
            StateChanged?.Invoke(this, state);
        }

        public void Close()
        {
            if (_closed)
                return;
            _reportTimer?.Dispose();
            lock (_arrivals)
            {
                _feedbackStopped = true;
                _feedbackTimer?.Dispose();
            }
            _reorderTimer?.Dispose();
            _pacer?.Dispose();
            foreach (var reorder in _reorderList)
                reorder.Dispose();
            lock (_sync)
            {
                foreach (var fec in _fecs.Values)
                    fec.Dispose();
            }
            try
            {
                SendGoodbyes();
            }
            catch (Exception)
            {
            }
            _closed = true;
            try
            {
                // its data channels closed, of an ABORT the peer has before the close_notify
                _channels?.Dispose();
                _sctp?.Abort();
                _sctp?.Dispose();
                // its close_notify, which ends the session at the peer
                _dtlsTransport?.Close();
            }
            catch (Exception)
            {
            }
            _dtls?.Close();
            _earlyDtls = null;
            _agent?.Close();
            // its keys' native resources, of no packet in protection then
            (_srtp as IDisposable)?.Dispose();
            lock (_sync)
                SignalingState = SignalingState.Closed;
            SetState(PeerConnectionState.Closed);
        }

        public void Dispose() => Close();
    }
}
