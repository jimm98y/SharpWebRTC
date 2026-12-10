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
    /// <summary>The state of a peer connection, named as in WebRTC's RTCPeerConnectionState.</summary>
    public enum PeerConnectionState
    {
        New,
        Connecting,
        Connected,
        Disconnected,
        Failed,
        Closed
    }

    /// <summary>The direction of a media description (RFC 8866 6.7), seen from this connection's side.</summary>
    public enum MediaDirection
    {
        SendRecv,
        SendOnly,
        RecvOnly,
        Inactive
    }

    /// <summary>The progress of a connection's offer/answer exchange, named as in WebRTC's RTCSignalingState (RFC 8829 3.2).</summary>
    public enum SignalingState
    {
        /// <summary>No offer is under way: the connection may make an offer, or answer the peer's.</summary>
        Stable,

        /// <summary>The connection's offer is waiting for the peer's answer, set with <see cref="PeerConnection.SetAnswer"/>.</summary>
        HaveLocalOffer,

        /// <summary>The peer's first offer is being answered while its candidates are gathered.</summary>
        HaveRemoteOffer,

        /// <summary>
        /// The connection's offer was answered provisionally (RFC 8829 4.1.10.1): media and ICE run as for a final answer, but
        /// the peer still has to answer the offer finally, set with <see cref="PeerConnection.SetAnswer(string, bool)"/>.
        /// </summary>
        HaveRemotePrAnswer,

        Closed
    }

    /// <summary>
    /// A media description of the session, in either direction: either one added with <see cref="PeerConnection.AddTrack(string, MediaDirection, RtpFormat[])"/>,
    /// which is offered or answers a media description of the same kind in the peer's offer; or one created from the peer's
    /// offer, which receives. Once answered, it holds the negotiated formats.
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

        /// <summary>The MID of its media description; for an added track, null until it is offered or answers one.</summary>
        public string Mid { get; internal set; }

        /// <summary>
        /// Its formats: for an added track, the ones given until negotiation; after that, the negotiated ones, with the offer's
        /// payload types - for a track that answered, the offerer's, which it must send with.
        /// </summary>
        public IReadOnlyList<RtpFormat> Formats { get; internal set; }

        // its RTX formats (RFC 4588), each with the payload type it retransmits ("a=fmtp:<pt> apt=<pt>"); the negotiated ones,
        // or for an added track, the ones it offers
        internal (int PayloadType, int Apt, RtpFormat Format)[] Rtx { get; private set; } = Array.Empty<(int, int, RtpFormat)>();

        internal void SetRtx(IEnumerable<RtpFormat> formats)
            => Rtx = formats.Select(f => (f.PayloadType, PeerConnection.Apt(f), f)).Where(r => r.Item2 >= 0).ToArray();

        /// <summary>
        /// For received simulcast (RFC 8853), the RIDs of its layers as named in the peer's offer - each layer has its own
        /// source, identified by <see cref="RtpPacketEventArgs.Rid"/>; otherwise empty.
        /// </summary>
        public IReadOnlyList<string> Rids => Layers.Select(l => l.Name).ToList();

        // for received simulcast: each layer's RID - as bytes, as the header extension carries it - and its source once
        // bound; and for each retransmission source, the source it repairs
        internal (byte[] Rid, string Name)[] Layers { get; private set; } = Array.Empty<(byte[], string)>();
        private readonly Dictionary<uint, string> _layerOfSsrc = new Dictionary<uint, string>();
        private readonly Dictionary<string, uint> _ssrcOfLayer = new Dictionary<string, uint>();
        private readonly Dictionary<uint, uint> _repaired = new Dictionary<uint, uint>();

        internal void SetLayers(IEnumerable<string> rids)
        {
            Layers = rids.Select(r => (System.Text.Encoding.ASCII.GetBytes(r), r)).ToArray();
        }

        // the layer with the given RID bytes, or null if there is none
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

        // binds the source of a packet carrying a RID to that layer; bound only once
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

        // the layer of a source, or null if there is none
        internal string RidOf(uint ssrc)
        {
            if (Layers.Length == 0)
                return null;
            lock (_layerOfSsrc)
                return _layerOfSsrc.TryGetValue(ssrc, out string layer) ? layer : null;
        }

        // for a retransmission source, the source it repairs: bound once, from its repaired RID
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

        // its negotiated FEC formats for what it receives: RED (RFC 2198) and ULPFEC (RFC 5109), and their payload types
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

        // for an RTX payload type, the payload type it retransmits; -1 if none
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

        // for a payload type, its RTX payload type; -1 if none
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
        /// The direction this connection requests for the track in the descriptions it writes. A new direction is negotiated in
        /// the next offer or answer - <see cref="PeerConnection.NegotiationNeeded"/> - and <see cref="CurrentDirection"/> keeps
        /// its old value until then.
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

        /// <summary>The last negotiated direction: null until its offer is answered; inactive if it was rejected or stopped.</summary>
        public MediaDirection? CurrentDirection { get; internal set; }

        /// <summary>Whether it is negotiated to send: sendrecv or sendonly, and neither rejected nor stopped.</summary>
        public bool IsSending => !IsStopped && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.SendOnly);

        /// <summary>Whether it is negotiated to receive: sendrecv or recvonly, and neither rejected nor stopped.</summary>
        public bool IsReceiving => !IsStopped && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.RecvOnly);

        /// <summary>
        /// Whether it is permanently stopped: by <see cref="Stop"/>, by an answer that rejected it, or by a peer's offer that
        /// set its media description's port to 0. It neither sends nor receives; its media description has port 0 in all later
        /// offers and answers.
        /// </summary>
        public bool IsStopped { get => _stopped; internal set => _stopped = value; }

        /// <summary>
        /// Stops the track permanently: it sends nothing more - except a BYE for its source, if it was sending - and receives
        /// nothing more; its media description has port 0 in the next offer or answer (<see cref="PeerConnection.NegotiationNeeded"/>).
        /// </summary>
        public void Stop()
        {
            if (_stopped)
                return;
            _stopped = true;
            Stopping?.Invoke(this);
        }

        // set by its connection: notified of a new direction and of the track stopping
        internal Action<MediaTrack> DirectionChanged;
        internal Action<MediaTrack> Stopping;

        /// <summary>The source (SSRC) of the packets it sends; assigned from the start, whether it is sending yet or not.</summary>
        public uint LocalSsrc => Sender?.Ssrc ?? 0;

        /// <summary>For an offered track, whether the answer rejected it: with port 0, with none of its formats, or with no direction left. It is then stopped too.</summary>
        public bool IsRejected { get; internal set; }

        internal RtpSender Sender { get; }

        // for sent simulcast (RFC 8853), its layers: the first uses the track's own source, the others each have their own; for
        // each, the extensions of its packets (its RID) and of its retransmissions (the repaired RID), and whether the peer accepts it
        internal SendLayer[] SendLayers { get; set; } = Array.Empty<SendLayer>();

        // its sending sources: one per layer, otherwise its own
        internal int SenderCount => SendLayers.Length > 0 ? SendLayers.Length : (Sender != null ? 1 : 0);

        internal RtpSender SenderAt(int index) => SendLayers.Length > 0 ? SendLayers[index].Sender : Sender;

        // whether the given source is one of its own, for its packets or its retransmissions
        internal bool UsesSsrc(uint ssrc)
        {
            for (int i = 0; i < SenderCount; i++)
            {
                // a layer's source may not be created yet
                var sender = SenderAt(i);
                if (sender != null && (sender.Ssrc == ssrc || sender.RtxSsrc == ssrc))
                    return true;
            }
            return false;
        }

        /// <summary>For sent simulcast, the RIDs of its layers; whether the peer accepted each is given by <see cref="IsLayerSending"/>.</summary>
        public IReadOnlyList<string> SendRids => SendLayers.Select(l => l.Rid).ToList();

        /// <summary>For sent simulcast, whether the peer's description accepted the layer with the given RID.</summary>
        public bool IsLayerSending(string rid) => SendLayers.Any(l => l.Rid == rid && l.Active);

        // when a key frame was last requested from it, in Stopwatch ticks
        internal long KeyFrameRequestedAt;

        // for an added track, the formats given, which an offer's formats are matched against; null for one created from an offer
        internal IReadOnlyList<RtpFormat> LocalFormats { get; }

        // the header extensions its packets carry, as negotiated for its media description; replaced whole on each negotiation
        internal volatile RtpExtensions Extensions = RtpExtensions.None;

        // the ID that "a=msid" names it by, for a sending track
        internal string Id { get; } = Guid.NewGuid().ToString("N");

        /// <summary>The sources whose packets arrived on it, in order of arrival.</summary>
        public IReadOnlyList<uint> Ssrcs { get { lock (_ssrcs) return _ssrcs.ToList(); } }
        internal readonly List<uint> _ssrcs = new List<uint>();

        public RtpFormat GetFormat(int payloadType)
        {
            // called twice per packet, so no closure is allocated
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

    // a layer of a track that sends simulcast
    internal sealed class SendLayer
    {
        public string Rid;
        public RtpSender Sender;
        public volatile RtpExtensions Extensions = RtpExtensions.None;
        public volatile RtpExtensions RtxExtensions = RtpExtensions.None;
        public volatile bool Active;
    }

    /// <summary>
    /// A complete encoded frame, raised by <see cref="PeerConnection.FrameReceived"/>: for H.264, H.265 and H.266, Annex B with
    /// 4-byte start codes; for AV1 a temporal unit, its OBUs with size fields and a temporal delimiter first; for VP9 a frame
    /// or a superframe; for VP8 a frame; for Opus, G.711 and G.722 a packet's payload - as SharpRTP's depacketizers produce
    /// them. Once the event returns, the object and its buffer are reused by the connection for the next frame: copy anything
    /// you want to keep.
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

        /// <summary>The source it came from.</summary>
        public uint Ssrc { get; private set; }

        /// <summary>For received simulcast, the RID of the layer it belongs to (RFC 8853); otherwise null.</summary>
        public string Rid { get; private set; }
    }

    /// <summary>
    /// A received RTP packet with its SRTP protection removed: the whole packet, including its header. Once the event
    /// returns, the object and its buffer are reused by the connection for the next packet: copy anything you want to keep.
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
            // the payload starts after the CSRCs and extensions and ends before any padding (RFC 3550 5.1)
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

        /// <summary>For received simulcast, the RID of the layer it belongs to (RFC 8853); otherwise null.</summary>
        public string Rid { get; internal set; }

        /// <summary>For audio with the audio level extension negotiated, its level (RFC 6464) in -dBov, from 0 (loudest) to 127; otherwise null.</summary>
        public int? AudioLevel { get; internal set; }

        /// <summary>For audio with the audio level extension negotiated, whether the sender detected voice in it; otherwise null.</summary>
        public bool? VoiceActivity { get; internal set; }

        /// <summary>For video with video orientation negotiated, the rotation to display it with, in degrees clockwise; otherwise null.</summary>
        public int? VideoRotation { get; internal set; }

        /// <summary>Where its payload begins in the buffer: after its header, its CSRCs and its header extensions.</summary>
        public int PayloadOffset { get; private set; }

        /// <summary>The length of its payload in bytes, excluding padding.</summary>
        public int PayloadCount { get; private set; }
    }

    /// <summary>
    /// A received compound RTCP packet with its SRTCP protection removed: its sender reports and its report blocks - for a
    /// sender, what the peer reports about how its packets arrive. Once the event returns, the object, its buffer, its lists
    /// and their reports are reused by the connection for the next packet: copy anything you want to keep.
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

        /// <summary>The report blocks of its receiver and sender reports, each paired with the reporting source - for a sender report, the sender's own.</summary>
        public IReadOnlyList<(uint Reporter, ReportBlock Block)> ReportBlocks => _reportBlocks;
        public DateTime Arrival { get; private set; }
    }

    /// <summary>
    /// A DTLS certificate shared by any number of connections, like RTCCertificate: generated once and given to each in
    /// <see cref="PeerConnectionOptions.Certificate"/>, so the cost of generating its key is paid once rather than per
    /// connection. All those connections then have the same fingerprint, as a browser's connections from one origin do.
    /// </summary>
    public sealed class PeerConnectionCertificate
    {
        internal SharpDTLS.TransportCertificate Certificate { get; }

        /// <summary>Its SHA-256 fingerprint, in the same form as <see cref="PeerConnection.LocalFingerprint"/>.</summary>
        public string Fingerprint { get; }

        /// <summary>When it expires: a connection set up after that time is not valid.</summary>
        public DateTime Expires { get; }

        private PeerConnectionCertificate(SharpDTLS.TransportCertificate certificate, DateTime expires)
        {
            Certificate = certificate;
            Fingerprint = DtlsCertificateUtils.Fingerprint(certificate.Certificate);
            Expires = expires;
        }

        /// <summary>Generates a new ECDSA P-256 certificate, like the one each connection makes when given none: valid for <paramref name="validity"/>, 30 days by default.</summary>
        public static PeerConnectionCertificate Generate(TimeSpan? validity = null)
        {
            DateTime expires = DateTime.UtcNow + (validity ?? TimeSpan.FromDays(30));
            return new PeerConnectionCertificate(DtlsCertificateUtils.GenerateECDSACertificate("WebRTC", DateTime.UtcNow.AddDays(-1), expires), expires);
        }
    }

    public sealed class PeerConnectionOptions
    {
        /// <summary>
        /// The connection's DTLS certificate, which other connections may share; if none is set (the default), the connection
        /// makes its own.
        /// </summary>
        public PeerConnectionCertificate Certificate { get; set; }

        /// <summary>The video codecs whose formats an answer accepts, by their rtpmap names.</summary>
        public static readonly string[] DefaultVideoCodecs = { "H264", "H265", "AV1", "VP9", "VP8" };

        /// <summary>The audio codecs whose formats an answer accepts.</summary>
        public static readonly string[] DefaultAudioCodecs = { "opus", "PCMU", "PCMA", "G722" };

        /// <summary>The ICE agent's options: its STUN servers and its addresses. Its role follows the answerer's - see the remarks on PeerConnection.</summary>
        public IceAgentOptions Ice { get; set; } = new IceAgentOptions();

        /// <summary>
        /// The codec packetizers used by <see cref="PeerConnection.SendFrame(MediaTrack, ReadOnlySpan{byte}, uint, int)"/>, keyed
        /// by encoding name (case-insensitive), each created for the format it sends: initially those of SharpRTP's
        /// <see cref="RTPPayloadFormats.Packetizers"/> - H264, H265, H266, AV1, VP9 and VP8, opus, PCMU, PCMA and G722 with one
        /// frame per packet, and the others it has. Setting one adds a codec or replaces the one with that name; removing one
        /// means no frames are sent for that codec. Changes take effect only if made before the connection sends.
        /// </summary>
        public IDictionary<string, Func<RtpFormat, IRTPPacketizer>> Packetizers { get; } = FramePacketizers.CreatePacketizers();

        /// <summary>
        /// The codec depacketizers used by <see cref="PeerConnection.FrameReceived"/>, keyed by encoding name (case-insensitive),
        /// each created for the format it receives, one per source: initially those of SharpRTP's <see cref="RTPPayloadFormats.Depacketizers"/>
        /// for the codecs in <see cref="Packetizers"/>. Setting one adds a codec or replaces the one with that name; removing one
        /// means no frames are raised for that codec. Changes take effect only if made before the connection receives. A
        /// depacketizer that is an <see cref="IRTPHeaderExtensionReader"/> is given each packet's header extension before its payload.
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
        /// Whether the answer accepts a format from the offer, given the kind ("audio" or "video") and the format. By default it
        /// accepts a format in <see cref="DefaultVideoCodecs"/> for video, in <see cref="DefaultAudioCodecs"/> for audio, or, for
        /// any kind, a codec in <see cref="Depacketizers"/> as it is when the offer is answered: a codec added there is accepted.
        /// </summary>
        public Func<string, RtpFormat, bool> AcceptFormat { get; set; }

        /// <summary>
        /// How often RTCP reports are sent: a sender report for each sending track (RFC 3550 6.4.1); otherwise a receiver
        /// report, which keeps the sender from timing the session out.
        /// </summary>
        public TimeSpan ReportInterval { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How many sent packets each sending track keeps, to retransmit when the peer sends a NACK (RFC 4585 6.2.1); with 0,
        /// none are kept and NACKs are not answered.
        /// </summary>
        public int RetransmissionHistory { get; set; } = 512;

        /// <summary>
        /// The most packets each track retransmits per second, across all NACKs: if a peer asks for more, the rest are not
        /// sent, so that a NACK of a few bytes costs no more than a lossy path would.
        /// </summary>
        public int MaxRetransmissionsPerSecond { get; set; } = 200;

        /// <summary>
        /// The estimated path capacity, in bits per second, used before the peer's transport-wide feedback provides one
        /// (draft-ietf-rmcat-gcc-02): see <see cref="PeerConnection.EstimatedBitrate"/>.
        /// </summary>
        public long StartBitrate { get; set; } = 600_000;

        /// <summary>The lowest the estimate can fall to, in bits per second.</summary>
        public long MinBitrate { get; set; } = 30_000;

        /// <summary>The highest the estimate can grow to, in bits per second.</summary>
        public long MaxBitrate { get; set; } = 10_000_000;

        /// <summary>
        /// Whether video packets are paced: sent at 2.5 times the estimate rather than a whole frame at once, on tracks with
        /// the transport-wide sequence number negotiated. If the pace is too slow for what is sent, a queue of up to 2048
        /// packets builds up, and anything beyond it is sent immediately.
        /// </summary>
        public bool Pacing { get; set; } = true;

        /// <summary>
        /// For a source with its own fixed rate - a forwarded camera stream, with no encoder to follow the estimate - pace video
        /// packets no slower than they arrive (at the pacing's 2.5 times), rather than holding them for an estimate below that
        /// rate, which for such a source only delays them, by up to 2 s. False by default: with an encoder that follows the
        /// estimate, a drop in the estimate is respected immediately rather than only once the encoder catches up.
        /// </summary>
        public bool PaceAtSourceRate { get; set; }

        /// <summary>
        /// Whether transport-wide congestion control is negotiated - its header extension and "transport-cc" feedback
        /// (draft-holmer-rmcat-transport-wide-cc-extensions-01) - from which <see cref="PeerConnection.EstimatedBitrate"/> is
        /// estimated. True by default. If false, it is neither offered nor answered: for a sender with nothing to adapt (a
        /// single forwarded stream), the peer's 20 feedback packets a second and the 4 bytes added to each sent packet would be
        /// wasted. The estimate then comes only from the peer's REMB, based on abs-send-time, if it sends any.
        /// </summary>
        public bool TransportFeedback { get; set; } = true;

        /// <summary>
        /// If greater than zero, packets from each received source are delivered in sequence-number order: a packet after a
        /// gap is held until the gap is filled - by the retransmission a NACK requests - or for at most this long, after which
        /// the gap is given up; a packet older than one already delivered, or a duplicate, is dropped. If zero (the default),
        /// each packet is delivered as it arrives.
        /// </summary>
        public TimeSpan ReorderDelay { get; set; } = TimeSpan.Zero;

        /// <summary>If set, receives a line-by-line trace of what the connection does, including its ICE agent's if that has no trace of its own.</summary>
        public Action<string> Trace { get; set; }
    }

    /// <summary>
    /// A WebRTC peer connection (RFC 8829, 8834, 8835) for either side: one that answers an offer in order to receive - the
    /// offered media whose formats it accepts - or one that offers to send, as a media server does - the tracks added to it.
    /// All of them share one ICE transport - BUNDLE (RFC 9143) and rtcp-mux (RFC 5761) - as in WebRTC; its keys come from
    /// DTLS-SRTP (RFC 5764), from a handshake whose peer certificate must match the peer's fingerprint (RFC 8122).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first offer and answer fix the roles. When answering, the ICE agent is controlled, unless the offerer is ICE lite;
    /// if the agent is itself lite (per its options), the answer says so; its DTLS role is the client's, "active", unless the
    /// offer says the offerer is active itself. When offering, the ICE agent is controlling unless lite; DTLS is "actpass",
    /// and the role is whichever one the answer leaves it.
    /// </para>
    /// <para>
    /// After that, either side can offer again - <see cref="CreateOfferAsync"/> and <see cref="SetAnswer"/> - or answer -
    /// <see cref="CreateAnswerAsync"/> - one negotiation at a time (<see cref="SignalingState"/>): tracks can be added, stopped,
    /// or change direction (<see cref="NegotiationNeeded"/>, <see cref="TrackAdded"/>), with each media description kept in
    /// its place and ICE and the DTLS association left as they were; an offer with new ICE credentials restarts ICE (RFC 8445 9).
    /// </para>
    /// <para>
    /// RTP and RTCP are delivered as they arrive, with SRTP removed, each packet with its track; reports are sent once a
    /// second - a sender report for each track that sent, otherwise a receiver report - and <see cref="RequestKeyFrame"/>
    /// sends a Picture Loss Indication. <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/> sends a payload
    /// on a track, with an RTP header for its source, protected by SRTP; a NACK is answered from the kept packets, and a
    /// Picture Loss Indication or a Full Intra Request raises <see cref="KeyFrameRequested"/>.
    /// </para>
    /// The peer's end-of-candidates - from its description or trickled - is passed to the agent, on either side.
    /// </remarks>
    public sealed class PeerConnection : IDisposable
    {
        private readonly PeerConnectionOptions _options;
        private readonly object _sync = new object();
        private readonly SharpDTLS.TransportCertificate _certificate;
        // maps each RTP packet to its track, per the last negotiated descriptions; replaced whole on each new negotiation
        private volatile RtpDemux _demux = RtpDemux.Empty;
        private readonly Dictionary<uint, ReceptionStatistics> _statistics = new Dictionary<uint, ReceptionStatistics>();
        // the stats counters of each received source; guarded by _sync
        private readonly Dictionary<uint, InboundCounters> _inbound = new Dictionary<uint, InboundCounters>();
        // for each received video source with NACK negotiated, the packets it is missing; guarded by _sync
        private readonly Dictionary<uint, NackGenerator> _nacks = new Dictionary<uint, NackGenerator>();
        // with a reorder delay, a buffer per received source that puts its packets in order (guarded by _sync); and a list
        // of all of them, for the timer
        private readonly Dictionary<uint, ReorderBuffer> _reorders = new Dictionary<uint, ReorderBuffer>();
        private volatile ReorderBuffer[] _reorderList = Array.Empty<ReorderBuffer>();
        private Timer _reorderTimer;
        private Action<MediaTrack, byte[], int, DateTime> _deliver;
        // for each received source with ULPFEC negotiated, its media packets kept for FEC recovery; for audio with RED, the
        // last sequence number of each source, to tell what its redundancy recovers; guarded by _sync
        private readonly Dictionary<uint, UlpfecReceiver> _fecs = new Dictionary<uint, UlpfecReceiver>();
        private readonly Dictionary<uint, ushort> _redLast = new Dictionary<uint, ushort>();
        // for the tests and the browser check: RED packets received, and packets recovered by FEC and by RED's redundancy
        internal int _redReceived;
        internal int _fecReceived;
        internal int _fecRecovered;
        internal int _redRecovered;

        // for the browser check: delaying reports makes the peer measure a longer round trip and use FEC, as on a 150 ms path;
        // with NACKs off, the reports show the losses that its FEC responds to
        internal TimeSpan ReportDelay { get; set; }
        internal bool Nacking { get; set; } = true;
        private readonly List<MediaTrack> _tracks = new List<MediaTrack>();
        // the peer's candidates trickled before its offer was answered
        private readonly List<string> _pendingCandidates = new List<string>();
        private const int MaxPendingCandidates = 100;
        private const int MaxCandidateLength = 1024;
        // per offer: enough for a conference with many tracks, and far below the count that makes answering cost seconds and megabytes
        private const int MaxMediaDescriptions = 256;
        private readonly uint _ssrc;
        private readonly string _cname;
        private readonly string _sessionId = ((ulong)DateTime.UtcNow.Ticks & 0x7FFFFFFFFFFFFFFF).ToString(CultureInfo.InvariantCulture);
        private readonly string _streamId = Guid.NewGuid().ToString("N");
        private int _sessionVersion = 2;

        private IceAgent _agent;
        private IceDatagramTransport _dtls;
        // the peer's first DTLS flight, if it arrives before the pair is selected here: up to two handshake datagrams, kept for DTLS
        private List<byte[]> _earlyDtls;
        private IDtlsTransport _dtlsTransport;
        // once the handshake is done, incoming DTLS data is read as it arrives, on the thread it arrives on (DrainDtls), rather
        // than by a thread waiting on each connection
        private volatile bool _dtlsUp;
        private byte[] _dtlsBuffer;
        // counts calls to DrainDtls, so that only one reads at a time and none is missed
        private int _dtlsDrains;
        private ISrtpContext _srtp;
        // owned by the connection, taken while a packet is handled and returned afterwards: not per thread, because the agent's
        // receive loops move between thread-pool threads; a second loop running concurrently creates its own
        private RtpPacketEventArgs _rtpPacket;

        // for SendFrame, the packetizer of each track, layer and payload type, with the codec it was created for; for
        // FrameReceived, the frame state of each source
        private readonly ConcurrentDictionary<(MediaTrack Track, string Rid, int PayloadType), FrameWriter> _packetizers =
            new ConcurrentDictionary<(MediaTrack, string, int), FrameWriter>();
        private readonly ConcurrentDictionary<uint, FrameSource> _frameSources = new ConcurrentDictionary<uint, FrameSource>();
        private static readonly long KeyFrameRequestInterval = System.Diagnostics.Stopwatch.Frequency / 10;

        /// <summary>The largest packet payload a packetizer may produce: <see cref="IRTPPayloadWriter.MaxPayload"/>.</summary>
        internal const int MaxFramePayload = 1100;

        // the packetizer for a track, layer and payload type, with the codec it was created for, and the target of its payloads:
        //  a payload may come in parts - a payload format header, then the frame's data - each copied straight into the packet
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

        // a source's depacketizer, with the payload type it was created for, and the target of its frames: raised with the
        // packet being depacketized, to its handler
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
        // whether the handshake has begun: only once, when the pair is selected
        private bool _dtlsStarted;
        private Timer _reportTimer;
        // for congestion control: arrivals of the peer's packets to report, the estimate from the peer's feedback, and the video pacer
        private readonly TransportFeedback _arrivals = new TransportFeedback();
        private readonly BandwidthEstimator _estimator;
        private Pacer _pacer;
        // started by the first RTP packet received: a connection that only sends has nothing to report 20 times a second
        private Timer _feedbackTimer;
        private bool _feedbackStopped;
        private const int FeedbackIntervalMilliseconds = 50;
        private const double PacingFactor = 2.5;
        private volatile bool _closed;
        private int _unprotectFailures;
        // the data channels' SCTP association over DTLS (RFC 8261), created with the first channel created or offered
        private SctpAssociation _sctp;
        private DataChannelTransport _channels;
        // so that an SCTP packet in a DTLS record fits in a datagram of IceDatagramTransport.Mtu
        private const int SctpPacketSize = IceDatagramTransport.Mtu - 100;
        private const string DataChannelFormat = "webrtc-datachannel";
        // this side's SCTP port, matching SctpAssociationOptions.LocalPort, as browsers use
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

        /// <summary>The SHA-256 fingerprint of its certificate, in the form the answer uses: "AB:CD:...".</summary>
        public string LocalFingerprint { get; }

        public PeerConnectionState State { get; private set; } = PeerConnectionState.New;

        /// <summary>
        /// The estimated capacity of the path to the peer, in bits per second, based on the peer's transport-wide feedback on
        /// the packets sent (draft-ietf-rmcat-gcc-02): from the delay that builds up and from the losses. This is the rate the
        /// encoders should target, for all tracks together; without feedback, <see cref="PeerConnectionOptions.StartBitrate"/>.
        /// </summary>
        public long EstimatedBitrate => _estimator.Estimate;

        /// <summary>The round trip from the peer's last report on a sent source, or null if none yet: the same as <see cref="GetStats"/> gives, without building stats.</summary>
        public TimeSpan? RoundTripTime { get { long ticks = Interlocked.Read(ref _roundTripTicks); return ticks > 0 ? TimeSpan.FromTicks(ticks) : (TimeSpan?)null; } }

        private long _roundTripTicks;

        /// <summary>The video packets the pacer holds: the same as <see cref="GetStats"/> gives, without building stats.</summary>
        public int PacedPackets => _pacer?.Queued ?? 0;

        /// <summary>
        /// The estimate changed by 5% or more: in bits per second, raised on the thread that handled the feedback. If the peer
        /// sends REMB (draft-alvestrand-rmcat-remb-03), the estimate is kept below the rate it asks for - and for a peer without
        /// transport-wide feedback, the estimate is that rate.
        /// </summary>
        public event EventHandler<long> BitrateEstimateChanged;

        public SessionDescription RemoteDescription { get; private set; }

        public SessionDescription LocalDescription { get; private set; }

        /// <summary>
        /// The tracks: the negotiated ones in the order of their media descriptions (stopped ones included), then those added
        /// but not negotiated yet.
        /// </summary>
        public IReadOnlyList<MediaTrack> Tracks { get { lock (_sync) return _tracks.ToList(); } }

        /// <summary>Its ICE agent, once the offer is answered.</summary>
        public IceAgent IceAgent => _agent;

        public event EventHandler<PeerConnectionState> StateChanged;

        /// <summary>A local candidate, raised as it is gathered: to be trickled to the peer, if the signalling supports it.</summary>
        public event EventHandler<IceCandidate> LocalCandidate;

        public event EventHandler<RtpPacketEventArgs> RtpPacketReceived;

        /// <summary>
        /// A complete encoded frame, assembled from a source's packets by its codec's depacketizer in
        /// <see cref="PeerConnectionOptions.Depacketizers"/>; a codec with no depacketizer raises no frames. A frame with a
        /// lost packet is dropped, and on a video track a key frame is requested (<see cref="RequestKeyFrame"/>), at most once
        /// per source every 100 ms. For VP8, VP9 and AV1, frames before the first key frame - when joining a source midway -
        /// are dropped too, as lost; for H.264, H.265 and H.266, if a frame cannot be decoded because what came before it is
        /// missing, it is up to the receiver to request a key frame.
        /// </summary>
        public event EventHandler<EncodedFrameEventArgs> FrameReceived;

        public event EventHandler<RtcpPacketEventArgs> RtcpPacketReceived;

        /// <summary>A sending track is asked for a key frame: by the peer's Picture Loss Indication (RFC 4585 6.3.1) or Full Intra Request (RFC 5104 4.3.1).</summary>
        public event EventHandler<MediaTrack> KeyFrameRequested;

        /// <summary>A data channel the peer opened.</summary>
        public event EventHandler<DataChannelEventArgs> DataChannelReceived;

        /// <summary>
        /// Creates a data channel (RFC 8831): the first one is offered in an "application" media description of its own; it
        /// opens once DTLS and SCTP are up. If created after negotiation and no data channel has been negotiated yet, a
        /// negotiation is needed.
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

        // the data channels, created on first use; called with _sync held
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

        // once a data channel media description is negotiated and DTLS is up, SCTP connects, from both sides (RFC 8841 9.3)
        private void ConnectSctp()
        {
            lock (_sync)
            {
                if (_sctp == null || _dtlsTransport == null || !_lines.Any(l => l.IsData))
                    return;
            }
            _sctp.ConnectAsync().ContinueWith(t => Trace($"SCTP not connected: {t.Exception.InnerException?.Message}"), TaskContinuationOptions.OnlyOnFaulted);
        }

        // from the peer's data channel media description: its SCTP port (RFC 8841 5.2, or "a=sctpmap" from the earlier
        // drafts), 5000 if none is given, settable until SCTP connects; the largest message it accepts (RFC 8841 6), 64 KiB
        // if none is given. Called with _sync held
        private void SetRemoteSctp(MediaDescription media)
        {
            var channels = DataChannels();
            if (ushort.TryParse(media.GetAttribute("sctp-port") ?? SctpMapPort(media), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port)
                && port != 0 && _sctp.State == SctpState.Closed)
                _sctp.RemotePort = port;
            if (long.TryParse(media.GetAttribute("max-message-size"), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                channels.MaxMessageSize = size;
        }

        // for a data channel media description in the style of the drafts before RFC 8841 - "m=application 9 DTLS/SCTP 5000"
        // and "a=sctpmap:5000 webrtc-datachannel 1024" - its port, taken from its format; otherwise null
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

        // a media description of the session, as the last negotiation left it: with a track, or rejected - peer media this
        // side accepted none of, or a stopped track - its place kept in every later offer (RFC 8829 5.2.2)
        private sealed class MediaLine
        {
            public string Kind;
            public string Protocol;
            public string Mid;
            public IReadOnlyList<string> FormatIds;
            public MediaTrack Track;
            // the data channels' description, negotiated or offered: it has no track
            public bool IsData;
        }

        // the negotiated header extensions and their IDs, kept in later offers (RFC 8285 6); guarded by _sync
        private readonly Dictionary<string, int> _extensionIds = new Dictionary<string, int>();

        // from a media description negotiated for a track - the peer's offer or its answer - sets the extensions the track's
        // packets carry; called with _sync held
        private void Negotiated(MediaTrack track, MediaDescription media)
        {
            bool transportSequence = _options.TransportFeedback;
            foreach (var (id, uri) in RtpExtensions.Answered(media, transportSequence))
                _extensionIds[uri] = id;
            track.Extensions = RtpExtensions.Of(media, track.Mid, transportSequence: transportSequence);
            // for sent simulcast: the layers the peer's description accepts (RFC 8853 5.3) in "a=simulcast:recv"; if none,
            // only the first, as a single stream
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

        // the session's media descriptions from the last negotiation; and, for the offer under way, the ones it offers
        private List<MediaLine> _lines = new List<MediaLine>();
        private List<MediaLine> _offeredLines;
        // one negotiation at a time: starting a second while one is under way throws InvalidOperationException
        private int _negotiating;
        // set when the tracks changed since the last offer, to be raised as NegotiationNeeded once stable
        private bool _negotiationNeeded;
        // for the offer under way: the local description before it, and whether a negotiation was needed then
        private SessionDescription _stableLocalDescription;
        private bool _neededAtOffer;

        /// <summary>The progress of its offer/answer exchange (RFC 8829 3.2): stable when none is under way.</summary>
        public SignalingState SignalingState { get; private set; } = SignalingState.Stable;

        /// <summary>
        /// The tracks changed in a way the peer must learn about through a new offer: a track was added, changed direction, or was
        /// stopped. Raised only after the first offer and answer are done, and only when stable: for a change made while an
        /// offer is under way, once it is answered. Raised on a thread-pool thread, after the call that made the change.
        /// </summary>
        public event EventHandler NegotiationNeeded;

        /// <summary>A track that now receives and did not before: raised for the peer's offer or answer, before the call returns.</summary>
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
        /// Answers an offer. Each of its media descriptions gets a track: the one negotiated for its mid; otherwise the first
        /// added, not yet negotiated track of its kind that has a format in the offer and a direction left; otherwise, if the
        /// offer sends, a new receiving track with the formats the options accept. A media description it accepts nothing from is rejected
        /// (RFC 8829 5.3.1: port 0). The first answer gathers the candidates - included in the answer itself, and also raised
        /// as <see cref="LocalCandidate"/> - and starts ICE with the offer's candidates. A later offer, from either side, may
        /// add media descriptions, stop some (with port 0) and change their directions and formats; with new ICE credentials,
        /// ICE restarts and the answer carries the agent's new credentials.
        /// </summary>
        /// <exception cref="InvalidOperationException">When an offer of its own is under way: glare, which one side resolves by rolling back.</exception>
        /// <exception cref="NotSupportedException">
        /// When a first offer has none of the accepted media; when an ICE lite offer is made to a lite answerer; or when a
        /// later offer reorders or drops negotiated media descriptions, has a different fingerprint, or swaps the DTLS roles,
        /// which would need a new DTLS association. In any of these cases, nothing in the connection changes.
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
                    // RFC 8842 5.3: an offer of "active" makes the answerer passive, the DTLS server; otherwise ("actpass",
                    // "passive") the answerer is the client
                    _isDtlsClient = setup != "active";
                    if (_channels != null)
                        _channels.IsDtlsClient = _isDtlsClient;

                    // RFC 8445 6.1.1: with a lite peer, the full agent controls; with two lite agents, neither would check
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
                    // keep the DTLS association: "actpass" keeps the roles; claiming the role this side has would need a new one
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
            // raised after the negotiation is done, so a handler may make its own offer or answer
            Negotiated(added);
            return result;
        }

        // the ICE credentials and fingerprint of a description, from its first media description that is not rejected
        private static (string Ufrag, string Password, string Fingerprint) ReadTransport(SessionDescription remote, MediaDescription transport, string what, string parameter)
        {
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException($"The {what} has no ICE credentials, or no fingerprint.", parameter);
            // "<hash> <value>" (RFC 8122 5), checked before anything is changed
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

        // for a later description: checks the fingerprint matches the current DTLS association
        private void CheckFingerprint(string fingerprint, string what)
        {
            int space = fingerprint.IndexOf(' ');
            if (!string.Equals(fingerprint.Substring(space + 1).Trim(), _remoteFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"The {what} is of another fingerprint: a new DTLS association is not done.");
        }

        // for a later offer: each media description negotiated for a track must stay in its place, with its mid and kind; a
        // rejected one may be reused for another (RFC 8829 5.2.2: recycled); new ones come after them; no mid twice. Called
        // with _sync held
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

        // on the peer's first description: sets its credentials and candidates, adds those trickled before it, and starts ICE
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

        // applies the answer to an offer: each media description gets its track - a new one, or an added one - with the
        // accepted formats and direction; a negotiated one that is now rejected has its track stopped; tracks are ordered
        // like the media descriptions, the rest after. Returns the tracks that now receive and did not. Called with _sync held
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
                    // port 0, or none of its formats left: stopped by the peer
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

        // after a negotiation: raises TrackAdded for the tracks that now receive; if something changed since the offer, or
        // added tracks were not taken by any media description, a negotiation is needed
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

        // for a track of this connection: subscribes to its direction changes and its stopping
        private void Own(MediaTrack track)
        {
            track.DirectionChanged = t => NeedNegotiation();
            track.Stopping = OnStopping;
        }

        private void OnStopping(MediaTrack track)
        {
            // a BYE (RFC 3550 6.6) for each source that has sent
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
                // before the first offer or answer, the change is simply part of it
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

        // what the answer accepts of a media description in the offer: its track (null if one is to be created for it), its
        // formats with the offer's payload types, and the direction left from the offer's and the track's
        private sealed class Answered
        {
            public MediaDescription Media;
            public MediaTrack Track;
            public List<RtpFormat> Formats;
            public List<RtpFormat> Rtx;
            public List<RtpFormat> Fec;
            public List<string> Rids;
            public MediaDirection Direction;
            // the data channels' description: it has no track
            public bool IsData;
        }

        /// <summary>
        /// For each media description in the offer, the part of it the answer accepts, or null if rejected: the track negotiated
        /// for its mid; otherwise the first added, not yet negotiated track of its kind that has one of its formats and a
        /// direction left; otherwise, if the offer sends, a track to be created with the formats the options accept. None for
        /// the mid of a stopped track.
        /// </summary>
        private List<Answered> Match(SessionDescription offer, IReadOnlyList<MediaTrack> tracks)
        {
            var answered = new List<Answered>();
            var used = new HashSet<MediaTrack>();
            foreach (var media in offer.Media)
            {
                // only the first data channel media description (RFC 8841 5.1)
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
                // the direction the offer leaves this side: if the offer sends, this side receives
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

        // for a peer media description that sends simulcast (RFC 8853 5.2): its RIDs from "a=simulcast:send", each declared
        // by an "a=rid:<rid> send", the first of each set of alternatives, paused ones included; otherwise none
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

        // for a track and a media description in the offer: the offer's formats that match the track's (for a track created
        // from the offer, those the options accept) and the direction left; null if no format matches
        private Answered Take(MediaTrack track, MediaDescription media, List<RtpFormat> offered, MediaDirection direction)
        {
            var formats = track.LocalFormats == null
                ? offered.Where(f => IsCodec(f) && _options.AcceptFormat(media.Kind, f)).ToList()
                : offered.Where(f => IsCodec(f) && track.LocalFormats.Any(local => IsSameCodec(local, f))).OrderBy(f => Preference(track.LocalFormats, f)).ToList();
            if (formats.Count == 0)
                return null;
            var answered = Intersect(track.Direction, direction);
            // FEC only for what it receives
            var fec = Receives(answered) ? FecOf(media.Kind, offered, formats) : new List<RtpFormat>();
            return new Answered { Media = media, Track = track, Formats = formats, Fec = fec, Rtx = RtxOf(offered, formats.Concat(fec)), Rids = Receives(answered) ? SimulcastOf(media) : new List<string>(), Direction = answered };
        }

        // same name, clock rate and channels; for H.264, also the same packetization mode (RFC 6184 8.1), since a different
        // one is another payload format
        // For H264, the offer's formats whose profile matches a local format come first, in the local formats' order (a
        //  stable sort): the track sends with the first answered format, and when a browser listed Constrained Baseline first
        //  in its offer, a camera's High profile was sent as Constrained Baseline. For other codecs, the offer's order.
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

        // the profile_idc from "profile-level-id"; if absent, Baseline's (RFC 6184 8.1: the default is 420010)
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

        // for an RTX format, the payload type it retransmits (RFC 4588 8.6); -1 for any other format
        internal static int Apt(RtpFormat format)
            => string.Equals(format.Name, "rtx", StringComparison.OrdinalIgnoreCase) && format.GetParameters().TryGetValue("apt", out string apt)
                && int.TryParse(apt, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : -1;

        // the offer's RTX formats for the accepted formats
        private static List<RtpFormat> RtxOf(IEnumerable<RtpFormat> offered, IEnumerable<RtpFormat> taken)
            => offered.Where(f => Apt(f) >= 0 && taken.Any(t => t.PayloadType == Apt(f))).ToList();

        private static bool IsNamed(RtpFormat format, string name) => string.Equals(format.Name, name, StringComparison.OrdinalIgnoreCase);

        // the offer's FEC formats this side receives: for video, RED and ULPFEC together; for audio, RED whose redundancy
        // uses only the accepted formats ("a=fmtp:<pt> 111/111", RFC 2198 5)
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

        // the tracks the answer receives, each with its media description from the offer
        private static IEnumerable<(MediaTrack, MediaDescription)> Received(IEnumerable<Answered> answered)
            => answered.Where(a => a != null && !a.IsData && Receives(a.Direction)).Select(a => (a.Track, a.Media)).ToList();

        // adds a description's candidates and its end-of-candidates (RFC 8840 4.4), at session or media level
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
        /// Adds a candidate the peer trickled (RFC 8838): "candidate:..." from its "a=candidate" line; "end-of-candidates", or
        /// an empty one - a browser's last - means the peer has no more. One that arrives before the peer's description (its
        /// offer answered, or its answer set) is kept until then, since a peer trickles as soon as it gathers.
        /// </summary>
        public bool AddRemoteCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = "end-of-candidates";
            // a candidate line is about a hundred characters: one far longer is not a candidate
            if (candidate.Length > MaxCandidateLength)
                return false;
            lock (_sync)
            {
                if (_agent == null || RemoteDescription == null)
                {
                    // kept until the description arrives, up to a limit: past it, nothing more is kept from a peer that trickles endlessly
                    if (_pendingCandidates.Count >= MaxPendingCandidates)
                        return false;
                    _pendingCandidates.Add(candidate);
                    return true;
                }
            }
            return _agent.AddRemoteCandidate(candidate);
        }

        /// <summary>Adds a send-only track: see <see cref="AddTrack(string, MediaDirection, RtpFormat[])"/>.</summary>
        public MediaTrack AddTrack(string kind, params RtpFormat[] formats) => AddTrack(kind, MediaDirection.SendOnly, formats);

        /// <summary>
        /// Adds a track with the given kind ("audio" or "video"), requested direction, and formats in order of preference. A
        /// payload type shared with another track must be the same codec (RFC 9143 7.5). When offering, it gets a media
        /// description of its own; when answering, it takes the first media description in an offer that is of its kind, has
        /// one of its formats (same name, clock rate and channels, and for H.264 the same packetization mode), was not taken by
        /// another track, and leaves a direction from the offer's and its own. For video with no feedback given, "nack",
        /// "nack pli" and "ccm fir" are offered for each format. Once the first offer and answer are done, adding a track
        /// needs a negotiation: <see cref="NegotiationNeeded"/>.
        /// </summary>
        public MediaTrack AddTrack(string kind, MediaDirection direction, params RtpFormat[] formats) => AddTrack(kind, direction, null, formats);

        /// <summary>
        /// Adds a simulcast video track (RFC 8853) with the given layer RIDs, each 1 to 16 letters and digits, in the order
        /// they are offered ("a=rid:&lt;rid&gt; send", "a=simulcast:send"); each layer has its own source, its packets carry its
        /// RID, and it is sent with <see cref="SendRtp(MediaTrack, string, ReadOnlySpan{byte}, uint, bool, int)"/>. If the peer
        /// accepts no simulcast, as a receiving browser does not, only the first layer is sent, as a single stream. Otherwise
        /// the same as <see cref="AddTrack(string, MediaDirection, RtpFormat[])"/>.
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
                // an RTX payload type this side chose gives way to a given format, as long as its track is not yet offered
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
                // for video, an RTX format is offered for each format (RFC 4588), with payload types no track uses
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
                // for simulcast, a source per layer, the first being the track's own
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

        // a new source of its own, with a random first sequence number (RFC 3550 5.1); called with _sync held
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
        /// Creates an offer for the tracks: the negotiated media descriptions, each in its place - with port 0 for a stopped or
        /// rejected track - followed by a new one for each track added since; its DTLS setup is "actpass". The first offer
        /// gathers the candidates - included in the offer itself, and also raised as <see cref="LocalCandidate"/> - with its ICE
        /// agent controlling unless lite; a later one, from either side, uses the candidates already gathered and the current
        /// credentials. Set the answer with <see cref="SetAnswer"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">When a first offer has no tracks or data channels, or when an offer or answer is under way.</exception>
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
                    // the state a rollback returns to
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
        /// Rolls back its unanswered offer (RFC 8829 4.1.10.2): the connection is stable again, with the descriptions and tracks
        /// as they were before it - tracks first offered in it have no media description again; the changes it carried are to
        /// be offered again (<see cref="NegotiationNeeded"/>). On glare - a peer offer that arrives while this side's own is
        /// under way - the polite side rolls back and answers the peer's (<see cref="CreateAnswerAsync"/>); the other side
        /// ignores the peer's offer. If a first offer is rolled back, its ICE agent is closed: the next offer or answer creates
        /// a new one, with the matching role.
        /// </summary>
        /// <remarks>
        /// The pattern assumes a signaling channel that preserves the order of what each side sends, as a WebSocket does: the
        /// polite side's answer must arrive before the offer it makes afterwards for what it rolled back - otherwise the other
        /// side, whose own offer is still unanswered, ignores that offer too, and neither side offers again.
        /// </remarks>
        /// <exception cref="InvalidOperationException">When no offer of its own is under way, or when an answer is being made.</exception>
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

        // undoes the offer under way: clears the mids of tracks first offered in it, restores the previous description, marks
        // its changes to be offered again; for the first offer, closes its agent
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
                    // the first offer: there was no answer, and no completed negotiation after which another could be needed
                    closed = _agent;
                    _agent = null;
                    _negotiationNeeded = false;
                }
                SignalingState = SignalingState.Stable;
            }
            closed?.Close();
        }

        // the negotiated media descriptions, then one for each track not offered yet, with a mid of its own; called with _sync held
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
            // for the data channels, if none is negotiated yet: one after them (RFC 8841 5.1)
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
        /// Sets the peer's answer to the offer: its ICE credentials, candidates and fingerprint; for the first answer, the DTLS
        /// role it leaves this side (RFC 8842 5.3: "active" makes it the server, "passive" the client), and ICE starts; a later
        /// one must keep the same fingerprint and roles. Each offered track gets the formats the answer accepted and the
        /// direction left from its own and the answer's; one it rejected - port 0, none of its formats, or no direction left -
        /// is stopped.
        /// </summary>
        /// <exception cref="InvalidOperationException">When no offer is under way.</exception>
        /// <exception cref="NotSupportedException">
        /// When a first answer accepts none of the tracks, when a lite answer is given to a lite offer, or when a later answer
        /// has a different fingerprint or swaps the DTLS roles. In any of these cases, nothing in the connection changes.
        /// </exception>
        public void SetAnswer(string answer) => SetAnswer(answer, false);

        /// <summary>
        /// Sets the peer's answer to the offer, as <see cref="SetAnswer(string)"/> does; with <paramref name="provisional"/>, a
        /// pranswer - applied like a final one, with its media started, but the offer stays under way in
        /// <see cref="SignalingState.HaveRemotePrAnswer"/>, awaiting the final answer or another provisional one.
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
                // an answer without "setup" takes the default for an answer to an actpass offer: "active" (RFC 8842 5.2)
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

                // for each offered track, the answer's media description with its mid, or in its place, and what it accepted
                var taken = new List<(MediaTrack Track, MediaDescription Media, List<RtpFormat> Formats, List<RtpFormat> Rtx, List<RtpFormat> Fec, MediaDirection Direction)>();
                var lines = _offeredLines;
                // for the offered data channels, the answer's media description with their mid; null if rejected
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
                    // the direction left from the answerer's and this side's: if none is left, rejected as if its port were 0
                    var negotiated = media == null ? MediaDirection.Inactive : Intersect(track.Direction, Reverse(ParseDirection(media.GetDirection(remote))));
                    var formats = media == null || IsRejected(media) || negotiated == MediaDirection.Inactive
                        ? new List<RtpFormat>()
                        : media.GetFormats().Where(f => track.Formats.Any(o => o.PayloadType == f.PayloadType) && IsCodec(f)).ToList();
                    // the offered FEC and RTX formats the answer kept for the formats it accepted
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
                    // for a provisional answer, the offer is kept for the final one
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

        // a media description this connection writes, for a track it offers or for a media description in the peer's offer
        private sealed class MediaSection
        {
            public string Kind;
            public string Protocol;
            public string Mid;
            // for a rejected one: port 0, with the offer's formats unchanged (RFC 8866 5.14)
            public bool IsRejected;
            public IReadOnlyList<string> RejectedFormatIds;
            public IReadOnlyList<RtpFormat> Formats;
            // its FEC and RTX formats, listed after the others
            public IReadOnlyList<RtpFormat> Fec;
            public IReadOnlyList<RtpFormat> Rtx;
            // for received simulcast, the RIDs of its layers; for sent simulcast, the layers it offers or the answer accepts
            public IReadOnlyList<string> Rids;
            public IReadOnlyList<string> SendRids;
            public Func<RtpFormat, IEnumerable<string>> Feedback;
            public string Setup;
            public MediaDirection Direction;
            public bool ReducedSize;
            // its header extensions, an "a=extmap" for each (RFC 8285)
            public List<(int Id, string Uri)> Extensions;
            // for a sending one, its source and its "a=msid"
            public MediaTrack Track;
            // for the data channels: "a=sctp-port" and "a=max-message-size", with no formats or direction
            public bool IsData;
            // for an answer to an offer using "a=sctpmap": the port as its format, and an "a=sctpmap" for it
            public bool SctpMap;
        }

        // port 0 means rejected - unless it has "a=bundle-only" (RFC 8843 6): it uses only the BUNDLE transport, as Firefox
        // offers every media description except the first of each kind, under its "balanced" bundle policy (RFC 8829 4.1.1)
        private static bool IsRejected(MediaDescription media) => media.Port == 0 && !media.HasAttribute("bundle-only");

        private static bool Sends(MediaDirection direction) => direction == MediaDirection.SendRecv || direction == MediaDirection.SendOnly;

        private static bool Receives(MediaDirection direction) => direction == MediaDirection.SendRecv || direction == MediaDirection.RecvOnly;

        private static MediaDirection ToDirection(bool sends, bool receives)
            => sends ? (receives ? MediaDirection.SendRecv : MediaDirection.SendOnly) : (receives ? MediaDirection.RecvOnly : MediaDirection.Inactive);

        // the direction left from what both sides ask for: sending needs one side that sends and one that receives (RFC 8829 5.3.1)
        private static MediaDirection Intersect(MediaDirection local, MediaDirection offered)
            => ToDirection(Sends(local) && Sends(offered), Receives(local) && Receives(offered));

        // the peer's direction seen from this side: its sendonly is this side's recvonly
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

        // each offered media description for a track: its formats (the negotiated ones, once negotiated) and DTLS "actpass";
        // for a given format, its feedback, or for video with none given, NACK, PLI and FIR; for a negotiated format, the
        // feedback this side acts on. A stopped or rejected one gets port 0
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

        // the answer's media description for each of the offer's: for an accepted one, its track's formats and direction; the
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
                    // if the offer receives simulcast, the layers of this track that it accepts
                    SendRids = a.Track != null && Sends(a.Direction) && SimulcastOf(media, "recv").Count > 0
                        ? a.Track.SendLayers.Where(l => l.Active).Select(l => l.Rid).ToList() : null,
                    Feedback = format => AnswerFeedback(format, a.Direction),
                    Setup = _isDtlsClient ? "active" : "passive",
                    Direction = a.Direction,
                    ReducedSize = media.HasAttribute("rtcp-rsize"),
                    // the offer's header extensions that are supported, with the offer's IDs (RFC 8285 6)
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

        // the subset of the offer's feedback for a format that this side acts on: when receiving, the PLI it sends; when
        // sending, the NACK, PLI and FIR it answers
        private IEnumerable<string> AnswerFeedback(RtpFormat format, MediaDirection direction)
        {
            return format.Feedback.Where(type =>
                type == "transport-cc" ? _options.TransportFeedback && (Receives(direction) || Sends(direction))
                : type == "nack pli" ? Receives(direction) || Sends(direction)
                : type == "nack" ? Receives(direction) || Sends(direction)
                : (type == "ccm fir" || type == "goog-remb") && Sends(direction)).ToList();
        }

        // in an offer, or in an answer to an offer that has it: "a=extmap-allow-mixed" (RFC 8285 6), so the peer may send
        // extensions in both forms, since this side reads both
        private SessionDescription WriteDescription(IReadOnlyList<MediaSection> sections, IReadOnlyList<IceCandidate> candidates, bool allowMixed)
        {
            var description = new SessionDescription();
            description.Lines.Add(new SdpLine('v', "0"));
            // one session, its version incremented with each answer (RFC 8866 5.2)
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

            // all the gathered candidates of the single transport, in its first media description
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
                // the SCTP port browsers use, and the largest message it accepts: no larger than its receive window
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
                // for received simulcast: each layer's RID, and the list of layers (RFC 8853 5.3)
                foreach (string rid in section.Rids)
                    media.Lines.Add(SdpLine.Attribute("rid", rid + " recv"));
                media.Lines.Add(SdpLine.Attribute("simulcast", "recv " + string.Join(";", section.Rids)));
            }
            bool simulcast = section.SendRids != null && section.SendRids.Count > 0;
            if (simulcast)
            {
                // for sent simulcast: each layer's RID, and the list of layers; its sources identified by RID only, as browsers do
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
                // its source, and the stream and track it belongs to (RFC 5576, RFC 8830)
                string ssrc = section.Track.LocalSsrc.ToString(CultureInfo.InvariantCulture);
                // with RTX, its retransmission source alongside it (RFC 4588 8.1)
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

        // No dedicated thread: the handshake awaits its datagrams (DoHandshakeAsync with IDatagramArrival), each read on the
        // thread it arrived on, with the rest on pool threads - with a thread per connection's handshake, setting up 1000
        // connections started 2000 threads and cost a twentieth of their CPU.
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
            // the peer's close_notify: DtlsTransport.Receive reports it the same way as a timeout, with -1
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
                // the peer's certificate did not match the offer's fingerprint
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

            // no thread waits on DTLS after the handshake: what arrives - SCTP for the data channels, retransmissions of the
            // handshake's end, the peer's close_notify - is read as it arrives (DrainDtls), and what arrived during the
            // handshake's last steps is read now. A thread per connection meant 2000 threads for 1000 data channel connections,
            // each woken for every packet: most of the kernel time per message. SharpDTLS retransmits on its own timer, not on a read.
            _dtlsBuffer = new byte[transport.GetReceiveLimit()];
            _dtlsUp = true;
            DrainDtls();
        }

        // Reads what DTLS has queued, on the thread it arrived on, without waiting: one call runs at a time, and it reads the
        // other callers' datagrams too - none of them waits, and nothing is missed, since it reads again for each call made
        // while it was reading. So SCTP still runs on one thread at a time, as it did with the dedicated DTLS thread.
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
                // the peer's ClientHello, arriving on a path its check validated before this side selected it: kept, since
                //  if lost it is resent only a second later; only handshake records, at most two, and only from the agent's
                //  authenticated peer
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

            // unprotected in place: the buffer belongs to the agent and holds only this datagram until the event returns
            byte[] buffer = e.Buffer;
            byte[] relayed = null;
            if (e.Offset != 0)
            {
                // relayed: copied into a buffer the connection keeps, so no allocation per packet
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

        // handles the datagram's SRTP or SRTCP packet, at the start of the buffer
        private void OnSrtp(ISrtpContext srtp, byte[] buffer, int count)
        {
            DateTime arrival = DateTime.UtcNow;

            if (RTCPUtilities.IsRTCP(buffer.AsSpan(0, count)))
            {
                if (srtp.UnprotectRtcp(buffer, count, out int length) != 0)
                    return;
                // owned by the connection, its lists and reports reused from the last packet: no allocation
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
                // simulated loss on arrival, judged by the header SRTP leaves in the clear: before SRTP has seen its index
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
                // records the arrival of the transport-wide sequence number, reported in the next feedback
                if (demux.TransportSequenceExtensionId != 0 && _options.TransportFeedback && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.TransportSequenceExtensionId, out var transport) && transport.Length >= 2)
                    _arrivals.Record(BinaryPrimitives.ReadUInt16BigEndian(transport), BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8)), TransportFeedback.NowMicroseconds());
                var track = demux.Route(buffer.AsSpan(0, length));
                // a stopped track receives nothing more, even before the peer has been told
                if (track == null || track.IsStopped)
                    return;
                // RTX (RFC 4588 4): the retransmitted packet is restored in place - its source, its sequence number from the
                // first 2 bytes of the payload, and the payload type the RTX one is associated with; a packet with no payload,
                // such as the peer's padding-only probes, is dropped
                int apt = track.AptOf(payloadType);
                if (apt >= 0)
                {
                    length = Unwrap(demux, track, buffer, length, apt);
                    if (length == 0)
                        return;
                    payloadType = apt;
                }

                // RED (RFC 2198): the packet is unwrapped in place to its primary block; if the primary block is ULPFEC, the
                // packet it recovers, if any; for audio with a redundant block, the previous packet, if it is missing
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

        // the length of an RTP packet's header in bytes, including its CSRCs and its extensions
        private static int HeaderLength(byte[] buffer, int length)
        {
            int at = 12 + 4 * (buffer[0] & 0x0F);
            if ((buffer[0] & 0x10) != 0 && length >= at + 4)
                at += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(at + 2));
            return Math.Min(at, length);
        }

        // for a FEC packet: its sequence number is recorded - for the source's statistics, NACKs and ordering - and the
        // packet it recovers, if any, is delivered as if received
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

        // for an audio RED packet with a redundant block: if the previous packet is missing - one lost since the last arrival -
        // rebuilds it from the block and this packet's header, with a sequence number one less and the block's timestamp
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

        // handles a track's media packet at the start of the buffer: statistics, NACKs, FEC store, ordering and the event; for
        // one not to be delivered - FEC, which uses a sequence number of the source - only its sequence number is recorded; one
        // that FEC itself recovered is not stored again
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
                    // if a peer sends from ever more sources, the excess is dropped: each source's state is kept permanently
                    if (_statistics.Count >= RtpDemux.MaxBindings)
                        return;
                    statistics = new ReceptionStatistics();
                    _statistics[ssrc] = statistics;
                    _inbound[ssrc] = new InboundCounters { Track = track, ClockRate = clockRate };
                    lock (track._ssrcs)
                        track._ssrcs.Add(ssrc);
                    // for video with NACK negotiated, its losses are requested again (RFC 4585 6.2.1)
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
                // delivered in order; the buffer keeps its own copy of what it holds
                reordered.Insert(track, sequence, deliver ? buffer : null, length, arrival, System.Diagnostics.Stopwatch.GetTimestamp());
                return;
            }
            if (deliver)
                Deliver(track, buffer, length, arrival);
        }

        // the peer's report blocks for the sending tracks: stores what it reports for each, and the round trip (RFC 3550 6.4.1:
        // the arrival time minus the sender report's time minus the delay since it, in units of 1/65536 s)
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
        /// Its statistics as of now: for the transport, each received source, each sending track, and each data channel
        /// (<see cref="PeerConnectionStats"/>). A new, independent snapshot is made on each call.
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

        // for sending tracks: answers a NACK from the kept packets, reports a PLI or FIR (RFC 4585 6.2.1, 6.3.1; RFC 5104 4.3.1)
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
                    // REMB: the bitrate the peer asks for, as a 6-bit exponent and an 18-bit mantissa
                    int exponent = buffer[at + 17] >> 2;
                    long mantissa = ((buffer[at + 17] & 0x03) << 16) | (buffer[at + 18] << 8) | buffer[at + 19];
                    _estimator.OnRemb(exponent > 40 ? long.MaxValue : mantissa << exponent);
                    if (_estimator.Changed)
                        EstimateChanged();
                }
                else if (type == PacketType.PayloadFeedback && format == 4)
                {
                    // a Full Intra Request: each entry names the source it asks
                    for (int entry = at + 12; entry + 8 <= at + size; entry += 8)
                        RequestedKeyFrame(BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(entry)), fir: true);
                }
                else if (type == PacketType.TransportFeedback && format == TransportFeedback.Format)
                {
                    // when the sent packets arrived: updates the estimate, and the pacing from it
                    if (_estimator.OnFeedback(buffer.AsSpan(at, size), TransportFeedback.NowMicroseconds()) && _estimator.Changed)
                        EstimateChanged();
                }
                else if (type == PacketType.TransportFeedback && format == 1)
                {
                    // a generic NACK: each entry has a packet's sequence number, and a bit for each of the 16 after it
                    var track = SendingTrackOf(mediaSsrc, out var source);
                    if (track == null)
                        continue;
                    Interlocked.Increment(ref source.NacksReceived);
                    // only the first sequence numbers of a NACK packet are acted on: more than that is not from a lossy path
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

        // delivers a packet, in order when from a reorder buffer; also used by the tests
        internal void Deliver(MediaTrack track, byte[] buffer, int length, DateTime arrival)
        {
            var packet = (Interlocked.Exchange(ref _rtpPacket, null) ?? new RtpPacketEventArgs()).Set(track, track.GetFormat(buffer[1] & 0x7F), buffer, length, arrival);
            packet.Rid = track.RidOf(packet.Ssrc);
            // for audio, its level (RFC 6464: -dBov from 0 to 127, and voice activity); for video, its orientation's rotation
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

        // for FrameReceived: passes the packet to its source's depacketizer - created for the payload type's codec from
        // Depacketizers - which raises each complete frame; when one is dropped, a key frame is requested for a video track
        private void DeliverFrame(RtpPacketEventArgs packet, EventHandler<EncodedFrameEventArgs> handler)
        {
            // no lambda per packet: one here would allocate a delegate for every packet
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
                // passes the packet's header extension to a depacketizer that reads one: its profile, then its data (RFC 3550 5.3.1)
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

        // in the reorder buffers, gives up on gaps that have been waited for long enough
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

        // restores the packet an RTX packet retransmits, in place, and returns its length; 0 if empty or the source is unknown
        private static int Unwrap(RtpDemux demux, MediaTrack track, byte[] buffer, int length, int apt)
        {
            uint rtxSsrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            // for simulcast, the layer its repaired RID names (RFC 8852 3.4), since there is no "a=ssrc-group"
            ReadOnlySpan<byte> repairedRid = default;
            if (demux.RepairedRidExtensionId != 0 && RtpHeader.TryFindExtension(buffer.AsSpan(0, length), demux.RepairedRidExtensionId, out var repaired))
                repairedRid = repaired;
            uint media;
            if (track.Layers.Length > 0 ? !track.TryGetRepaired(rtxSsrc, repairedRid, out media) : !demux.TryGetMediaOfRtx(rtxSsrc, out media))
            {
                // for a track with a single source, that source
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
            // its padding is dropped too
            buffer[0] &= 0xDF;
            buffer[1] = (byte)((buffer[1] & 0x80) | apt);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), original);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8), media);
            return end - 2;
        }

        // when the estimate changed: updates the pacing rate and raises the event
        private void EstimateChanged()
        {
            long estimate = _estimator.Estimate;
            var pacer = _pacer;
            if (pacer != null)
                pacer.Rate = (long)(estimate * PacingFactor);
            BitrateEstimateChanged?.Invoke(this, estimate);
        }

        private MediaTrack SendingTrackOf(uint ssrc) => SendingTrackOf(ssrc, out _);

        // the track of a sending source, including its layers' sources, and the source itself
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
            // for a peer that asks repeatedly - such as a FIR with a hundred entries - at most once per tenth of a second
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Interlocked.Read(ref track.KeyFrameRequestedAt);
            if (last != 0 && now - last < System.Diagnostics.Stopwatch.Frequency / 10)
                return;
            Interlocked.Exchange(ref track.KeyFrameRequestedAt, now);
            KeyFrameRequested?.Invoke(this, track);
        }

        // the most sequence numbers acted on from one NACK packet
        private const int MaxNackedPerPacket = 64;

        // for a NACK: the packet resent either exactly as it was sent, protected as it was with the same SRTP index, or as an
        // RTX packet when the track has RTX
        private void Retransmit(MediaTrack track, RtpSender sender, ushort sequence) => Retransmit(track, sender, sequence, false);

        // for a probe: RTX only, with its own transport-wide sequence number and no budget; returns the bytes sent, 0 if none
        private int Retransmit(MediaTrack track, RtpSender sender, ushort sequence, bool probe)
        {
            var srtp = _srtp;
            if (srtp == null)
                return 0;
            byte[] packet;
            int length;
            int transportSequence = -1;
            // copied under the source's lock into a pooled buffer and sent outside the lock: the packets it numbers must not
            // wait for these
            lock (sender)
            {
                byte[] kept;
                bool isProtected;
                ReadOnlyMemory<byte> shared;
                if (!(probe ? sender.TryProbe(sequence, out kept, out length, out isProtected, out shared) : sender.TryRetransmit(sequence, out kept, out length, out isProtected, out shared)))
                    return 0;
                // a packet kept as it was sent, with its original transport-wide sequence number and SRTP index: no probe
                if (isProtected && probe)
                    return 0;
                if (isProtected)
                {
                    // resent as it was sent
                    packet = ArrayPool<byte>.Shared.Rent(SendRoom + length + IceAgent.SendTail);
                    Buffer.BlockCopy(kept, 0, packet, SendRoom, length);
                }
                else
                {
                    // RTX (RFC 4588 4): its own source and sequence numbers, a payload of the original sequence number
                    // followed by the original payload, and a transport-wide sequence number of its own
                    int rtxPayloadType = track.RtxOf(kept[1] & 0x7F);
                    if (rtxPayloadType < 0)
                        return 0;
                    int at = 12 + 4 * (kept[0] & 0x0F);
                    if ((kept[0] & 0x10) != 0)
                        at += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(kept.AsSpan(at + 2));
                    // for a simulcast layer, with the layer's repaired RID
                    var extensions = track.Extensions;
                    foreach (var layer in track.SendLayers)
                    {
                        if (layer.Sender == sender)
                            extensions = layer.RtxExtensions;
                    }
                    int headerLength = RtpHeaderLength + extensions.Length;
                    // the payload as it was sent: from the kept packet, or from one shared by many connections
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

        // for the tests: the number of probe packets sent
        internal int _probesSent;

        // 1 while a probe runs: one at a time
        private int _probing;

        // how often a probe tops up what is sent to its rate: on Windows, the timers tick every 15.6 ms whatever is asked
        private const int ProbeTickMilliseconds = 5;

        /// <summary>
        /// Probes whether the path can carry <paramref name="bitrate"/>, in bits per second: for <paramref name="duration"/>,
        /// what a video track sends is topped up to that rate with RTX copies of its recent packets - which the peer drops as
        /// duplicates, as with browsers' probes. Then, once the peer's transport-wide feedback on them has arrived, if the rate
        /// arrived without a queue building and with no more than 2% lost, <see cref="EstimatedBitrate"/> rises to it at once
        /// (raising <see cref="BitrateEstimateChanged"/>) rather than by 8% a second, and is kept, as for a sender that sends
        /// less than it may: for a source with its own rate - a camera's stream - this tells it can send a better one. Returns
        /// the rate the path was found to carry, in bits per second; 0 if none: on overuse or losses, if a probe is already
        /// running, if no sending video track has transport-wide feedback and RTX negotiated, or if it sent nothing recently
        /// to copy.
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
                // cycles through the last packets sent, newest first: the last 64, since a key frame has many
                int back = 0;
                while (!_closed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double elapsed = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - start) / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= duration.TotalSeconds)
                        break;
                    // what is due at the rate, minus what the media sent (its payloads; their headers are a few percent) and
                    //  what the probe already sent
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
                        break; // nothing recent to copy
                    await Task.Delay(ProbeTickMilliseconds, cancellationToken).ConfigureAwait(false);
                }
                _estimator.ProbeSent(TransportFeedback.NowMicroseconds());
                // nothing copied (no recent video) means no probe: what else arrived tells nothing about the rate
                if (sentBytes == 0)
                {
                    _estimator.EndProbe(0);
                    Trace("Probe: nothing of the video of late to copy.");
                    return 0;
                }
                // waits for the feedback on the last of them: the peer's 50 ms feedback interval, plus a round trip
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
                // on cancellation: the probe ends and nothing is taken from it
                _estimator.EndProbe(0);
                throw;
            }
            finally
            {
                Volatile.Write(ref _probing, 0);
            }
        }

        // for the tests and the browser check: the number of retransmissions sent with RTX
        internal int _rtxSent;

        #endregion // Receiving

        #region Sending

        private const int RtpHeaderLength = 12;

        // the room reserved before each SRTP and SRTCP packet sent: for a relay through an in-process TURN server, its header
        //  is written there and the packet sent where it is (IceAgent.SendInPlace), without copying it. On .NET 8 and later,
        //  SRTP protects a packet in place using spans; before that, SharpSRTP's arrays start at 0 with no room - the relay copies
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
        /// Sends a payload on a track: with an RTP header for its source, its next sequence number, and the given timestamp,
        /// marker and payload type - one of the formats the answer accepted - protected by SRTP into a pooled buffer. Returns
        /// false if nothing was sent: no DTLS keys yet, a track not negotiated to send (rejected, or with a direction that does
        /// not send), a payload type not accepted, or the connection closed. The caller may reuse the payload once it returns.
        /// </summary>
        public bool SendRtp(MediaTrack track, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
            => SendParts(track, null, payload, ReadOnlySpan<byte>.Empty, timestamp, marker, payloadType);

        /// <summary>
        /// Sends a payload on the layer of a simulcast track with the given RID: as <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte},
        /// uint, bool, int)"/>, from the layer's source, its packets carrying its RID. Also false for a layer the peer did not accept.
        /// </summary>
        public bool SendRtp(MediaTrack track, string rid, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            return rid != null && SendParts(track, rid, payload, ReadOnlySpan<byte>.Empty, timestamp, marker, payloadType);
        }

        // a payload in two consecutive parts - from a packetizer, its payload format header and the frame's data - copied
        //  straight into the packet: with a null RID, from the track's source, or for a simulcast track, its first layer's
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

        // sends the two-part payload from a source of a track, with the extensions its packets carry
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
                // numbered and protected in the same order, since the source's SRTP index follows its sequence numbers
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
                    // the packet's whole payload, taken before SRTP protects it in place
                    ReadOnlySpan<byte> payload = buffer.AsSpan(SendRoom + headerLength, payloadLength);
                    // with RTX negotiated for its format, its payload is kept for resending with RTX - one copy shared by the
                    //  senders on the thread that send the same payload; otherwise it is kept as SRTP protected it
                    bool rtx = track.RtxOf(payloadType) >= 0;
                    if (rtx)
                        sender.Remember(sequence, header[1], timestamp, payload);
                    if (ProtectRtpInRoom(srtp, buffer, length, out int protectedLength) != 0)
                        return false;
                    sender.NextSequence = unchecked((ushort)(sequence + 1));
                    sender.Sent(timestamp, payload.Length, format.ClockRate);
                    // with no NACK negotiated for its format - usually audio, since Opus has its own FEC - nobody can ask for it
                    //  again, so it is not kept: otherwise each viewer of a server would hold seconds of audio history for nothing
                    if (!rtx && format.Feedback.Contains("nack"))
                        sender.Remember(sequence, buffer, protectedLength, true, SendRoom);
                    if (DropOutgoing?.Invoke(sequence) == true)
                        return true;
                    // video with the transport-wide sequence number is paced: the buffer belongs to the pacer from now on; for a
                    //  source with its own rate, even without it negotiated, sent from the pacer's threads at its rate - for a
                    //  server with many viewers, sending each packet to each of them happens off the stream's thread, which
                    //  fell behind doing it
                    if (pacer != null && track.Kind == "video" && (transportSequence >= 0 || _options.PaceAtSourceRate))
                    {
                        paced = true;
                        return pacer.Send(buffer, protectedLength, transportSequence);
                    }
                    // audio also goes through the pacer's thread, at the front: a stream with many viewers sends from the pacers' threads, not one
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

        // the transport-wide sequence number for the next packet on any track (draft-holmer-rmcat-transport-wide-cc-extensions)
        private int _transportSequence;

        private ushort NextTransportSequence() => unchecked((ushort)Interlocked.Increment(ref _transportSequence));

        /// <inheritdoc cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>
        public bool SendRtp(MediaTrack track, byte[] payload, int offset, int count, uint timestamp, bool marker, int payloadType)
            => SendRtp(track, new ReadOnlySpan<byte>(payload, offset, count), timestamp, marker, payloadType);

        /// <summary>
        /// Sends an encoded frame on a track, at its RTP timestamp, with the given payload type - one of the formats the answer
        /// accepted: for H.264, H.265 and H.266 an Annex B access unit, for AV1 a temporal unit of OBUs, for VP9 a frame or a
        /// superframe, for VP8 a frame, each in as many packets as needed, the last one marked; for Opus, G.711 and G.722 one
        /// frame per packet - using SharpRTP's packetizers by default. Returns false if one of its
        /// packets was not sent, as <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>, or if the payload
        /// type is not the track's. Call from one thread at a time per track; the caller may reuse the frame once it returns.
        /// </summary>
        /// <exception cref="NotSupportedException">When the format's codec has no packetizer in <see cref="PeerConnectionOptions.Packetizers"/>.</exception>
        public bool SendFrame(MediaTrack track, ReadOnlySpan<byte> frame, uint timestamp, int payloadType)
            => SendFrame(track, null, frame, timestamp, payloadType);

        /// <summary>
        /// Sends an encoded frame on the layer of a simulcast track with the given RID: as <see cref="SendFrame(MediaTrack,
        /// ReadOnlySpan{byte}, uint, int)"/>, from the layer's source. With a null RID, from the track's source.
        /// </summary>
        /// <exception cref="NotSupportedException">When the format's codec has no packetizer in <see cref="PeerConnectionOptions.Packetizers"/>.</exception>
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

        // for the tests: treats a sent packet, by sequence number, as lost, so the peer asks for it again
        internal Func<ushort, bool> DropOutgoing { get; set; }

        // for the tests and the browser check: treats a received packet, by source and sequence number, as lost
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

        // for each track that sent, a sender report and its CNAME; if none, a receiver report; the report blocks of the received
        // sources go in the first of them (RFC 3550 6.1, 6.4)
        // owned by the report timer, refilled each time rather than allocated anew: one report runs at a time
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

                    // a report and its CNAME back to back, as a compound packet, on the stack: sized for a sender report with all its blocks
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

        // the arrivals of the peer's packets with the transport-wide sequence number since the last feedback: one feedback
        // every 50 ms, after an empty receiver report, since a compound packet begins with one (RFC 3550 6.1); several if
        // there are more than one feedback can carry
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

                // a NACK for each source missing packets, after the same empty report
                long now = TransportFeedback.NowMicroseconds();
                lock (_sync)
                {
                    // uses the dictionary's own struct enumerator: no allocation every 50 ms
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

        // a BYE (RFC 3550 6.6) for each track that sent, in a compound packet that begins with a report, as every compound packet does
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

        /// <summary>Asks the senders of a track for a key frame: a Picture Loss Indication for each of its sources (RFC 4585 6.3.1).</summary>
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
                // closes its data channels, with an ABORT that reaches the peer before the close_notify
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
            // frees its keys' native resources, now that no packet is being protected
            (_srtp as IDisposable)?.Dispose();
            lock (_sync)
                SignalingState = SignalingState.Closed;
            SetState(PeerConnectionState.Closed);
        }

        public void Dispose() => Close();
    }
}
