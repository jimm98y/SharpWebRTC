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

using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Tls;
using SharpICE;
using SharpRTCP;
using SharpSRTP.DTLS;
using SharpSRTP.DTLSSRTP;
using SharpSRTP.SRTP;
using SharpWebRTC.SDP;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>
    /// A media description of the session: of an offer that was answered, one it receives, of the formats the answer took of
    /// it; of one this connection offered, one it sends - <see cref="PeerConnection.AddTrack"/> - of the formats the answer
    /// took of the offer's, once answered.
    /// </summary>
    public sealed class MediaTrack
    {
        internal MediaTrack(string kind, string mid, IReadOnlyList<RtpFormat> formats, RtpSender sender = null)
        {
            Kind = kind;
            Mid = mid;
            Formats = formats;
            Sender = sender;
        }

        /// <summary>"audio" or "video".</summary>
        public string Kind { get; }
        public string Mid { get; }
        public IReadOnlyList<RtpFormat> Formats { get; internal set; }

        /// <summary>Whether it is one this connection sends, rather than receives.</summary>
        public bool IsSending => Sender != null;

        /// <summary>The source of its packets, of one that sends; 0 of one that receives.</summary>
        public uint LocalSsrc => Sender?.Ssrc ?? 0;

        /// <summary>Of one that sends, whether the answer rejected it: of its port 0, or of none of its formats.</summary>
        public bool IsRejected { get; internal set; }

        internal RtpSender Sender { get; }

        // what "a=msid" names it of, of one that sends
        internal string Id { get; } = Guid.NewGuid().ToString("N");

        /// <summary>The sources whose packets came on it, as they came.</summary>
        public IReadOnlyList<uint> Ssrcs { get { lock (_ssrcs) return _ssrcs.ToList(); } }
        internal readonly List<uint> _ssrcs = new List<uint>();

        public RtpFormat GetFormat(int payloadType) => Formats.FirstOrDefault(f => f.PayloadType == payloadType);

        public override string ToString() => $"{Kind} {Mid}: {string.Join(", ", Formats)}";
    }

    /// <summary>
    /// An RTP packet received, its SRTP undone: the whole packet, its header with it. Its buffer is the connection's own again
    /// once the event returns: what is kept of it is to be copied.
    /// </summary>
    public sealed class RtpPacketEventArgs : EventArgs
    {
        internal RtpPacketEventArgs(MediaTrack track, RtpFormat format, byte[] buffer, int count, DateTime arrival)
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
        }

        public MediaTrack Track { get; }
        public RtpFormat Format { get; }
        public byte[] Buffer { get; }
        public int Offset => 0;
        public int Count { get; }
        public DateTime Arrival { get; }
        public bool Marker { get; }
        public int PayloadType { get; }
        public ushort SequenceNumber { get; }
        public uint Timestamp { get; }
        public uint Ssrc { get; }
    }

    /// <summary>
    /// A compound RTCP packet received, its SRTCP undone: its sender reports, and its report blocks - of a sender, what the
    /// peer says of how its packets arrive.
    /// </summary>
    public sealed class RtcpPacketEventArgs : EventArgs
    {
        internal RtcpPacketEventArgs(byte[] buffer, int count, IReadOnlyList<SenderReport> senderReports, IReadOnlyList<(uint Reporter, ReportBlock Block)> reportBlocks, DateTime arrival)
        {
            Buffer = buffer;
            Count = count;
            SenderReports = senderReports;
            ReportBlocks = reportBlocks;
            Arrival = arrival;
        }

        public byte[] Buffer { get; }
        public int Offset => 0;
        public int Count { get; }
        public IReadOnlyList<SenderReport> SenderReports { get; }

        /// <summary>The report blocks of its receiver and sender reports, each of the source it reports - of a sender, its own.</summary>
        public IReadOnlyList<(uint Reporter, ReportBlock Block)> ReportBlocks { get; }
        public DateTime Arrival { get; }
    }

    public sealed class PeerConnectionOptions
    {
        /// <summary>The video codecs whose formats an answer takes, of the names of their rtpmap.</summary>
        public static readonly string[] DefaultVideoCodecs = { "H264", "H265", "AV1", "VP9", "VP8" };

        /// <summary>The audio codecs whose formats an answer takes.</summary>
        public static readonly string[] DefaultAudioCodecs = { "opus", "PCMU", "PCMA", "G722" };

        /// <summary>The ICE agent's options: its STUN servers, its addresses. Its role is the answerer's - see the remarks of PeerConnection.</summary>
        public IceAgentOptions Ice { get; set; } = new IceAgentOptions();

        /// <summary>Whether the answer takes a format of the offer: of the kind - "audio", "video" - and the format.</summary>
        public Func<string, RtpFormat, bool> AcceptFormat { get; set; } = (kind, format) =>
            kind == "video" ? DefaultVideoCodecs.Contains(format.Name, StringComparer.OrdinalIgnoreCase)
            : kind == "audio" && DefaultAudioCodecs.Contains(format.Name, StringComparer.OrdinalIgnoreCase);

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
    /// Answering: the ICE agent is controlled, unless the offerer is ICE lite; lite itself, of its options, the answer says so.
    /// Its DTLS role is the client's, "active", unless the offer says it is the active one itself. A new offer of new ICE
    /// credentials restarts ICE (RFC 8445 9), the media and the DTLS association as they were. RTP and RTCP are handed up as
    /// they come, their SRTP undone; receiver reports go back once a second, and a Picture Loss Indication of
    /// <see cref="RequestKeyFrame"/>.
    /// </para>
    /// <para>
    /// Offering: the tracks of <see cref="AddTrack"/>, send-only, in an offer of <see cref="CreateOfferAsync"/> of all its
    /// candidates; the ICE agent controlling, unless lite; DTLS "actpass", its role the one the answer leaves it of
    /// <see cref="SetAnswer"/>. <see cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/> sends a payload of a
    /// track, of an RTP header of its source, protected by SRTP; a sender report of each track goes once a second, a NACK is
    /// answered of the packets kept, and a Picture Loss Indication or a Full Intra Request is <see cref="KeyFrameRequested"/>.
    /// </para>
    /// The peer's end-of-candidates - of its description, or trickled - is the agent's, of either side.
    /// </remarks>
    public sealed class PeerConnection : IDisposable
    {
        private readonly PeerConnectionOptions _options;
        private readonly object _sync = new object();
        private readonly Certificate _certificate;
        private readonly AsymmetricKeyParameter _privateKey;
        private readonly Dictionary<int, MediaTrack> _tracksByPayloadType = new Dictionary<int, MediaTrack>();
        private readonly Dictionary<uint, ReceptionStatistics> _statistics = new Dictionary<uint, ReceptionStatistics>();
        private readonly List<MediaTrack> _tracks = new List<MediaTrack>();
        // the peer's candidates trickled before its offer was answered
        private readonly List<string> _pendingCandidates = new List<string>();
        private const int MaxPendingCandidates = 100;
        private const int MaxCandidateLength = 1024;
        private readonly uint _ssrc;
        private readonly string _cname;
        private readonly string _sessionId = ((ulong)DateTime.UtcNow.Ticks & 0x7FFFFFFFFFFFFFFF).ToString(CultureInfo.InvariantCulture);
        private readonly string _streamId = Guid.NewGuid().ToString("N");
        private int _sessionVersion = 2;
        // of a connection that offered: the answer is the remote description
        private bool _isOfferer;

        private IceAgent _agent;
        private IceDatagramTransport _dtls;
        private IDtlsTransport _dtlsTransport;
        private ISrtpContext _srtp;
        private bool _isDtlsClient;
        private string _remoteFingerprintAlgorithm;
        private string _remoteFingerprint;
        private Thread _dtlsThread;
        private Timer _reportTimer;
        private volatile bool _closed;
        private int _unprotectFailures;

        public PeerConnection(PeerConnectionOptions options = null)
        {
            _options = options ?? new PeerConnectionOptions();
            var generated = DtlsCertificateUtils.GenerateECDSACertificate("WebRTC", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30));
            _certificate = generated.certificate;
            _privateKey = generated.key;
            LocalFingerprint = DtlsCertificateUtils.Fingerprint(X509CertificateStructure.GetInstance(_certificate.GetCertificateAt(0).GetEncoded()));

            byte[] random = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(random);
            _ssrc = BitConverter.ToUInt32(random, 0);
            _cname = Convert.ToBase64String(random, 4, 12);
        }

        /// <summary>The SHA-256 fingerprint of its certificate, as the answer has it: "AB:CD:...".</summary>
        public string LocalFingerprint { get; }

        public PeerConnectionState State { get; private set; } = PeerConnectionState.New;

        public SessionDescription RemoteDescription { get; private set; }

        public SessionDescription LocalDescription { get; private set; }

        /// <summary>The media: of an answer, those it accepted; of an offer, the tracks added, those the answer rejected too.</summary>
        public IReadOnlyList<MediaTrack> Tracks { get { lock (_sync) return _tracks.ToList(); } }

        /// <summary>Its ICE agent, once the offer is answered.</summary>
        public IceAgent IceAgent => _agent;

        public event EventHandler<PeerConnectionState> StateChanged;

        /// <summary>A local candidate, as it is gathered: to be trickled to the peer, if the signalling does.</summary>
        public event EventHandler<IceCandidate> LocalCandidate;

        public event EventHandler<RtpPacketEventArgs> RtpPacketReceived;

        public event EventHandler<RtcpPacketEventArgs> RtcpPacketReceived;

        /// <summary>A track that sends is asked for a key frame: of the peer's Picture Loss Indication (RFC 4585 6.3.1) or Full Intra Request (RFC 5104 4.3.1).</summary>
        public event EventHandler<MediaTrack> KeyFrameRequested;

        private void Trace(string message) => _options.Trace?.Invoke(message);

        #region Offer and answer

        /// <summary>
        /// Answers an offer: takes the media it sends of the formats the options accept, gathers the candidates - in the answer
        /// itself, and told of as <see cref="LocalCandidate"/> too - and begins ICE with the offer's candidates. What it does not
        /// take, it rejects (RFC 8829 5.3.1: a port of 0). A later offer, of the same media and fingerprint, is answered again: of
        /// new ICE credentials, ICE restarts, and the answer is of the agent's new ones.
        /// </summary>
        /// <exception cref="NotSupportedException">
        /// Of an offer of none of the media accepted; of an offer of ICE lite to a lite answerer; or of a later offer of other
        /// media, or of another fingerprint, which would be a new DTLS association.
        /// </exception>
        public async Task<string> CreateAnswerAsync(string offer, CancellationToken cancellationToken = default)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            if (_isOfferer)
                throw new InvalidOperationException("It offered: the peer's answer is of SetAnswer.");
            if (RemoteDescription != null)
                return AnswerAgain(offer);

            var remote = SessionDescription.Parse(offer);
            var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new ArgumentException("The offer has no media.", nameof(offer));
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException("The offer has no ICE credentials, or no fingerprint.", nameof(offer));
            int space = fingerprint.IndexOf(' ');
            _remoteFingerprintAlgorithm = fingerprint.Substring(0, space).Trim();
            _remoteFingerprint = fingerprint.Substring(space + 1).Trim().ToUpperInvariant();

            // RFC 8842 5.3: "active" of the offer leaves the answerer passive, the DTLS server; else - "actpass", "passive" -
            // the answerer is the client
            string setup = remote.GetAttribute(transport, "setup") ?? "actpass";
            _isDtlsClient = setup != "active";

            // RFC 8445 6.1.1: of a lite peer, the full agent controls; of two lite ones, neither would check
            bool remoteLite = remote.HasAttribute("ice-lite");
            if (remoteLite && _options.Ice.Lite)
                throw new NotSupportedException("The offerer is ICE lite, and so is this answerer: neither would check a pair.");
            _options.Ice.Role = IceRole.Controlled;
            CreateAgent();
            _agent.SetRemoteLite(remoteLite);

            var accepted = Accept(remote);
            if (accepted.Count == 0)
                throw new NotSupportedException("The offer sends none of the media of the formats accepted.");

            lock (_sync)
            {
                foreach (var media in remote.Media.Where(accepted.ContainsKey))
                {
                    var track = new MediaTrack(media.Kind, media.Mid, accepted[media]);
                    _tracks.Add(track);
                    foreach (var format in track.Formats)
                        _tracksByPayloadType[format.PayloadType] = track;
                }
            }

            var candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
            RemoteDescription = remote;
            LocalDescription = CreateAnswer(remote, accepted, candidates);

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
            return LocalDescription.ToString();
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

        // what is accepted of each media description: of the media it sends, the formats the options take
        private Dictionary<MediaDescription, List<RtpFormat>> Accept(SessionDescription remote)
        {
            var accepted = new Dictionary<MediaDescription, List<RtpFormat>>();
            foreach (var media in remote.Media)
            {
                string direction = media.GetDirection(remote);
                bool sends = direction == "sendonly" || direction == "sendrecv";
                if (media.Port == 0 || !sends || (media.Kind != "audio" && media.Kind != "video") || !media.Protocol.Contains("RTP"))
                    continue;
                var formats = media.GetFormats().Where(f => _options.AcceptFormat(media.Kind, f)).ToList();
                if (formats.Count > 0)
                    accepted[media] = formats;
            }
            return accepted;
        }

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

        // a later offer: of new ICE credentials, a restart; of the media and the DTLS association as they were
        private string AnswerAgain(string offer)
        {
            var remote = SessionDescription.Parse(offer);
            var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new ArgumentException("The offer has no media.", nameof(offer));
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException("The offer has no ICE credentials, or no fingerprint.", nameof(offer));
            int space = fingerprint.IndexOf(' ');
            if (!string.Equals(fingerprint.Substring(space + 1).Trim(), _remoteFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("The offer is of another fingerprint: a new DTLS association is not done.");

            var accepted = Accept(remote);
            var mids = remote.Media.Where(accepted.ContainsKey).Select(m => m.Kind + " " + m.Mid).ToList();
            List<string> before;
            lock (_sync)
                before = _tracks.Select(t => t.Kind + " " + t.Mid).ToList();
            if (!mids.SequenceEqual(before))
                throw new NotSupportedException("The offer is of other media than the first: only ICE is renegotiated.");

            bool remoteLite = remote.HasAttribute("ice-lite");
            if (remoteLite && _agent.IsLite)
                throw new NotSupportedException("The offerer is ICE lite, and so is this answerer: neither would check a pair.");
            _agent.SetRemoteLite(remoteLite);
            if (_agent.SetRemoteCredentials(ufrag, password))
                Trace("ICE restart of the offer");
            AddRemoteCandidates(remote);

            RemoteDescription = remote;
            _sessionVersion++;
            LocalDescription = CreateAnswer(remote, accepted, _agent.LocalCandidates);
            return LocalDescription.ToString();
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

        private SessionDescription CreateAnswer(SessionDescription offer, Dictionary<MediaDescription, List<RtpFormat>> accepted, IReadOnlyList<IceCandidate> candidates)
        {
            var answer = new SessionDescription();
            answer.Lines.Add(new SdpLine('v', "0"));
            // one session, its version up of each answer (RFC 8866 5.2)
            answer.Lines.Add(new SdpLine('o', $"- {_sessionId} {_sessionVersion.ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1"));
            answer.Lines.Add(new SdpLine('s', "-"));
            answer.Lines.Add(new SdpLine('t', "0 0"));
            if (_agent.IsLite)
                answer.Lines.Add(SdpLine.Attribute("ice-lite"));
            var mids = offer.Media.Where(accepted.ContainsKey).Select(m => m.Mid).Where(mid => mid != null).ToList();
            if (mids.Count > 0)
                answer.Lines.Add(SdpLine.Attribute("group", "BUNDLE " + string.Join(" ", mids)));

            bool first = true;
            foreach (var media in offer.Media)
            {
                var description = new MediaDescription { Kind = media.Kind, Protocol = media.Protocol };
                if (!accepted.TryGetValue(media, out var formats))
                {
                    // rejected: of its port 0, its formats as they were (RFC 8866 5.14)
                    description.Port = 0;
                    description.FormatIds.AddRange(media.FormatIds);
                    description.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
                    if (media.Mid != null)
                        description.Lines.Add(SdpLine.Attribute("mid", media.Mid));
                    description.Lines.Add(SdpLine.Attribute("inactive"));
                    answer.Media.Add(description);
                    continue;
                }

                description.Port = 9;
                description.FormatIds.AddRange(formats.Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)));
                description.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
                description.Lines.Add(SdpLine.Attribute("rtcp", "9 IN IP4 0.0.0.0"));
                description.Lines.Add(SdpLine.Attribute("ice-ufrag", _agent.LocalUfrag));
                description.Lines.Add(SdpLine.Attribute("ice-pwd", _agent.LocalPassword));
                description.Lines.Add(SdpLine.Attribute("ice-options", "trickle"));
                description.Lines.Add(SdpLine.Attribute("fingerprint", "sha-256 " + LocalFingerprint));
                description.Lines.Add(SdpLine.Attribute("setup", _isDtlsClient ? "active" : "passive"));
                if (media.Mid != null)
                    description.Lines.Add(SdpLine.Attribute("mid", media.Mid));
                description.Lines.Add(SdpLine.Attribute("recvonly"));
                description.Lines.Add(SdpLine.Attribute("rtcp-mux"));
                if (media.HasAttribute("rtcp-rsize"))
                    description.Lines.Add(SdpLine.Attribute("rtcp-rsize"));

                foreach (var format in formats)
                {
                    string id = format.PayloadType.ToString(CultureInfo.InvariantCulture);
                    string channels = format.Channels > 1 ? "/" + format.Channels.ToString(CultureInfo.InvariantCulture) : "";
                    description.Lines.Add(SdpLine.Attribute("rtpmap", $"{id} {format.Name}/{format.ClockRate.ToString(CultureInfo.InvariantCulture)}{channels}"));
                    // of feedback, the PLI this connection sends alone
                    if (format.Feedback.Contains("nack pli"))
                        description.Lines.Add(SdpLine.Attribute("rtcp-fb", id + " nack pli"));
                    if (!string.IsNullOrEmpty(format.Parameters))
                        description.Lines.Add(SdpLine.Attribute("fmtp", id + " " + format.Parameters));
                }

                // the candidates of the one transport, in its first media description, gathered all
                if (first)
                {
                    foreach (var candidate in candidates)
                        description.Lines.Add(SdpLine.Attribute("candidate", candidate.ToString().Substring("candidate:".Length)));
                    description.Lines.Add(SdpLine.Attribute("end-of-candidates"));
                    first = false;
                }
                answer.Media.Add(description);
            }
            return answer;
        }

        /// <summary>
        /// A track to send, before the offer: of the kind - "audio", "video" - and its formats, in the order of preference, each
        /// of a payload type of its own across the tracks, as BUNDLE tells them apart by it (RFC 9143 9.2). Of video, of no
        /// feedback given, "nack", "nack pli" and "ccm fir" are offered of each format.
        /// </summary>
        public MediaTrack AddTrack(string kind, params RtpFormat[] formats)
        {
            if (kind != "audio" && kind != "video")
                throw new ArgumentException("A track is of audio or of video.", nameof(kind));
            if (formats == null || formats.Length == 0)
                throw new ArgumentException("A track is of one format at least.", nameof(formats));
            lock (_sync)
            {
                if (_agent != null)
                    throw new InvalidOperationException("The tracks are added before the offer.");
                var used = new HashSet<int>(_tracks.SelectMany(t => t.Formats).Select(f => f.PayloadType));
                foreach (var format in formats)
                {
                    if (format.PayloadType < 0 || format.PayloadType > 127 || !used.Add(format.PayloadType))
                        throw new ArgumentException($"The payload type {format.PayloadType} is not one of its own.", nameof(formats));
                    if (format.ClockRate <= 0 || string.IsNullOrEmpty(format.Name))
                        throw new ArgumentException($"The format of {format.PayloadType} has no name or no clock rate.", nameof(formats));
                }

                byte[] random = new byte[6];
                uint ssrc;
                do
                {
                    using (var rng = RandomNumberGenerator.Create())
                        rng.GetBytes(random);
                    ssrc = BinaryPrimitives.ReadUInt32LittleEndian(random);
                }
                while (ssrc == 0 || ssrc == _ssrc || _tracks.Any(t => t.LocalSsrc == ssrc));
                var sender = new RtpSender(ssrc, BinaryPrimitives.ReadUInt16LittleEndian(random.AsSpan(4)), _options.RetransmissionHistory, _options.MaxRetransmissionsPerSecond);
                var track = new MediaTrack(kind, _tracks.Count.ToString(CultureInfo.InvariantCulture), formats.ToList(), sender);
                _tracks.Add(track);
                return track;
            }
        }

        /// <summary>
        /// The offer of the tracks added, send-only: gathers the candidates - in the offer itself, and told of as
        /// <see cref="LocalCandidate"/> too - its DTLS "actpass", its ICE agent controlling unless lite. The answer is of
        /// <see cref="SetAnswer"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">Of no tracks, of a connection that answered, or of one that offered already.</exception>
        public async Task<string> CreateOfferAsync(CancellationToken cancellationToken = default)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            lock (_sync)
            {
                if (_tracks.Count == 0)
                    throw new InvalidOperationException("No track to offer: AddTrack first.");
                if (_agent != null)
                    throw new InvalidOperationException("It offered or answered already.");
                _isOfferer = true;
                // RFC 8445 6.1.1: the offerer controls, unless it is lite
                _options.Ice.Role = _options.Ice.Lite ? IceRole.Controlled : IceRole.Controlling;
                CreateAgent();
            }
            var candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
            LocalDescription = CreateOffer(candidates);
            return LocalDescription.ToString();
        }

        private SessionDescription CreateOffer(IReadOnlyList<IceCandidate> candidates)
        {
            var offer = new SessionDescription();
            offer.Lines.Add(new SdpLine('v', "0"));
            offer.Lines.Add(new SdpLine('o', $"- {_sessionId} {_sessionVersion.ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1"));
            offer.Lines.Add(new SdpLine('s', "-"));
            offer.Lines.Add(new SdpLine('t', "0 0"));
            if (_agent.IsLite)
                offer.Lines.Add(SdpLine.Attribute("ice-lite"));
            List<MediaTrack> tracks;
            lock (_sync)
                tracks = _tracks.ToList();
            offer.Lines.Add(SdpLine.Attribute("group", "BUNDLE " + string.Join(" ", tracks.Select(t => t.Mid))));
            offer.Lines.Add(SdpLine.Attribute("msid-semantic", " WMS " + _streamId));

            bool first = true;
            foreach (var track in tracks)
            {
                var description = new MediaDescription { Kind = track.Kind, Port = 9, Protocol = "UDP/TLS/RTP/SAVPF" };
                description.FormatIds.AddRange(track.Formats.Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)));
                description.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
                description.Lines.Add(SdpLine.Attribute("rtcp", "9 IN IP4 0.0.0.0"));
                description.Lines.Add(SdpLine.Attribute("ice-ufrag", _agent.LocalUfrag));
                description.Lines.Add(SdpLine.Attribute("ice-pwd", _agent.LocalPassword));
                description.Lines.Add(SdpLine.Attribute("ice-options", "trickle"));
                description.Lines.Add(SdpLine.Attribute("fingerprint", "sha-256 " + LocalFingerprint));
                description.Lines.Add(SdpLine.Attribute("setup", "actpass"));
                description.Lines.Add(SdpLine.Attribute("mid", track.Mid));
                description.Lines.Add(SdpLine.Attribute("msid", _streamId + " " + track.Id));
                description.Lines.Add(SdpLine.Attribute("sendonly"));
                description.Lines.Add(SdpLine.Attribute("rtcp-mux"));

                foreach (var format in track.Formats)
                {
                    string id = format.PayloadType.ToString(CultureInfo.InvariantCulture);
                    string channels = format.Channels > 1 ? "/" + format.Channels.ToString(CultureInfo.InvariantCulture) : "";
                    description.Lines.Add(SdpLine.Attribute("rtpmap", $"{id} {format.Name}/{format.ClockRate.ToString(CultureInfo.InvariantCulture)}{channels}"));
                    var feedback = format.Feedback.Count > 0 || track.Kind != "video" ? (IEnumerable<string>)format.Feedback : new[] { "nack", "nack pli", "ccm fir" };
                    foreach (string type in feedback)
                        description.Lines.Add(SdpLine.Attribute("rtcp-fb", id + " " + type));
                    if (!string.IsNullOrEmpty(format.Parameters))
                        description.Lines.Add(SdpLine.Attribute("fmtp", id + " " + format.Parameters));
                }
                // its source, and the stream and track it is of (RFC 5576, RFC 8830)
                string ssrc = track.LocalSsrc.ToString(CultureInfo.InvariantCulture);
                description.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " cname:" + _cname));
                description.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " msid:" + _streamId + " " + track.Id));

                // the candidates of the one transport, in its first media description, gathered all
                if (first)
                {
                    foreach (var candidate in candidates)
                        description.Lines.Add(SdpLine.Attribute("candidate", candidate.ToString().Substring("candidate:".Length)));
                    description.Lines.Add(SdpLine.Attribute("end-of-candidates"));
                    first = false;
                }
                offer.Media.Add(description);
            }
            return offer;
        }

        /// <summary>
        /// The peer's answer to the offer: its ICE credentials, candidates and fingerprint; the DTLS role it leaves this one of
        /// (RFC 8842 5.3: of "active", the server; of "passive", the client); of each track, the formats it took, or that it
        /// rejected it. ICE begins.
        /// </summary>
        /// <exception cref="InvalidOperationException">Of a connection that did not offer, or that has its answer already.</exception>
        /// <exception cref="NotSupportedException">Of an answer that takes none of the tracks, or of a lite answer to a lite offer.</exception>
        public void SetAnswer(string answer)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(PeerConnection));
            if (!_isOfferer || LocalDescription == null)
                throw new InvalidOperationException("Of no offer: CreateOfferAsync first.");
            if (RemoteDescription != null)
                throw new InvalidOperationException("The answer is set already.");

            var remote = SessionDescription.Parse(answer);
            var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new NotSupportedException("The answer rejects every track.");
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException("The answer has no ICE credentials, or no fingerprint.", nameof(answer));
            int space = fingerprint.IndexOf(' ');
            _remoteFingerprintAlgorithm = fingerprint.Substring(0, space).Trim();
            _remoteFingerprint = fingerprint.Substring(space + 1).Trim().ToUpperInvariant();
            // an answer of no "setup" is of the default of an actpass offer's answerer: "active" (RFC 8842 5.2)
            _isDtlsClient = remote.GetAttribute(transport, "setup") == "passive";

            bool remoteLite = remote.HasAttribute("ice-lite");
            if (remoteLite && _agent.IsLite)
                throw new NotSupportedException("The answerer is ICE lite, and so is this offerer: neither would check a pair.");

            // of each track, the media description of its mid, or of its place
            List<MediaTrack> tracks;
            lock (_sync)
                tracks = _tracks.ToList();
            int accepted = 0;
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                var media = remote.Media.FirstOrDefault(m => m.Mid == track.Mid) ?? (i < remote.Media.Count ? remote.Media[i] : null);
                string direction = media?.GetDirection(remote);
                var taken = media == null || media.Port == 0 || (direction != "recvonly" && direction != "sendrecv")
                    ? new List<RtpFormat>()
                    : media.GetFormats().Where(f => track.Formats.Any(o => o.PayloadType == f.PayloadType)).ToList();
                if (taken.Count == 0)
                {
                    track.IsRejected = true;
                    Trace($"The answer rejects {track.Kind} {track.Mid}");
                    continue;
                }
                track.Formats = taken;
                accepted++;
            }
            if (accepted == 0)
                throw new NotSupportedException("The answer rejects every track.");

            RemoteDescription = remote;
            _agent.SetRemoteLite(remoteLite);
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

        #endregion // Offer and answer

        #region DTLS

        private void StartDtls()
        {
            lock (_sync)
            {
                if (_dtlsThread != null || _closed)
                    return;
                _dtls = new IceDatagramTransport(_agent);
                _dtlsThread = new Thread(RunDtls) { IsBackground = true, Name = "DTLS" };
            }
            _dtlsThread.Start();
        }

        private void RunDtls()
        {
            IDtlsSrtpPeer peer;
            if (_isDtlsClient)
                peer = new WebRtcDtlsSrtpClient(_certificate, _privateKey);
            else
                peer = new WebRtcDtlsSrtpServer(_certificate, _privateKey);
            peer.OnSessionStarted += (s, e) => OnSessionStarted(e);
            // the peer's close_notify: what DtlsTransport.Receive tells as it tells a timeout, of -1
            peer.OnAlert += (s, e) =>
            {
                Trace($"DTLS alert of the peer: {e.Level} {e.AlertType}");
                if (e.AlertType == TlsAlertTypesEnum.CloseNotify || e.Level == TlsAlertLevelsEnum.Fatal)
                    SetState(PeerConnectionState.Closed);
            };

            Trace($"DTLS handshake as the {(_isDtlsClient ? "client" : "server")}");
            IDtlsTransport transport = peer.DoHandshake(out string error, _dtls);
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
            SetState(PeerConnectionState.Connected);

            // what comes of DTLS after the handshake: retransmissions of its end, and the peer's close_notify
            byte[] buffer = new byte[IceDatagramTransport.Mtu];
            while (!_closed && State != PeerConnectionState.Closed)
            {
                try
                {
                    transport.Receive(buffer, 0, buffer.Length, 1000);
                }
                catch (Exception ex)
                {
                    if (!_closed)
                    {
                        Trace($"DTLS closed: {ex.Message}");
                        SetState(PeerConnectionState.Closed);
                    }
                    return;
                }
            }
        }

        private void OnSessionStarted(DtlsSessionStartedEventArgs e)
        {
            string algorithm = _remoteFingerprintAlgorithm.Replace("-", "").ToUpperInvariant();
            var peerCertificate = X509CertificateStructure.GetInstance(e.PeerCertificate.GetCertificateAt(0).GetEncoded());
            string fingerprint = DtlsCertificateUtils.Fingerprint(peerCertificate, algorithm);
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
                _dtls?.Enqueue(e.Buffer, e.Offset, e.Count);
                return;
            }
            if (first < 128 || first > 191 || e.Count < 12)
                return;

            var srtp = _srtp;
            if (srtp == null)
                return;

            // undone in place: the buffer is the agent's, of the datagram alone, until the event returns
            byte[] buffer = e.Buffer;
            if (e.Offset != 0)
            {
                buffer = new byte[e.Count];
                Buffer.BlockCopy(e.Buffer, e.Offset, buffer, 0, e.Count);
            }
            DateTime arrival = DateTime.UtcNow;

            if (RTCPUtilities.IsRTCP(buffer.AsSpan(0, e.Count)))
            {
                if (srtp.UnprotectRtcp(buffer, e.Count, out int length) != 0)
                    return;
                var reports = RTCPUtilities.ReadSenderReports(buffer.AsSpan(0, length));
                lock (_sync)
                {
                    foreach (var report in reports)
                    {
                        if (_statistics.TryGetValue(report.SSRC, out var statistics))
                            statistics.RecordSenderReportArrival(report.CompactNTP);
                    }
                }
                var blocks = RTCPUtilities.ReadReportBlocks(buffer.AsSpan(0, length));
                OnFeedback(buffer, length);
                RtcpPacketReceived?.Invoke(this, new RtcpPacketEventArgs(buffer, length, reports, blocks, arrival));
            }
            else
            {
                int result = srtp.UnprotectRtp(buffer, e.Count, out int length);
                if (result != 0 || length < 12)
                {
                    if (++_unprotectFailures <= 5)
                        Trace($"SRTP of an RTP packet not undone: {result}, of {e.Count} bytes");
                    return;
                }
                int payloadType = buffer[1] & 0x7F;
                MediaTrack track;
                lock (_sync)
                    _tracksByPayloadType.TryGetValue(payloadType, out track);
                if (track == null)
                    return;

                var packet = new RtpPacketEventArgs(track, track.GetFormat(payloadType), buffer, length, arrival);
                lock (_sync)
                {
                    if (!_statistics.TryGetValue(packet.Ssrc, out var statistics))
                    {
                        statistics = new ReceptionStatistics();
                        _statistics[packet.Ssrc] = statistics;
                        lock (track._ssrcs)
                            track._ssrcs.Add(packet.Ssrc);
                    }
                    statistics.RecordPacket(packet.SequenceNumber, packet.Timestamp, packet.Format.ClockRate);
                }
                RtpPacketReceived?.Invoke(this, packet);
            }
        }

        // of the tracks that send: a NACK answered of the packets kept, a PLI or FIR told of (RFC 4585 6.2.1, 6.3.1; RFC 5104 4.3.1)
        private void OnFeedback(byte[] buffer, int length)
        {
            foreach (var (at, size) in RTCPUtilities.SplitCompoundPacket(buffer.AsSpan(0, length)))
            {
                if (size < 12)
                    continue;
                int type = buffer[at + 1];
                int format = buffer[at] & 0x1F;
                uint mediaSsrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(at + 8));
                if (type == PacketType.PayloadFeedback && format == 1)
                {
                    RequestedKeyFrame(mediaSsrc);
                }
                else if (type == PacketType.PayloadFeedback && format == 4)
                {
                    // a Full Intra Request: of each of its entries, the source it asks of
                    for (int entry = at + 12; entry + 8 <= at + size; entry += 8)
                        RequestedKeyFrame(BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(entry)));
                }
                else if (type == PacketType.TransportFeedback && format == 1)
                {
                    // a generic NACK: of each entry, a packet's sequence number, and a bit of each of the 16 after it
                    var track = SendingTrackOf(mediaSsrc);
                    if (track == null)
                        continue;
                    // of a packet's NACK, the first of its sequence numbers alone: more is not a lossy path's
                    int asked = 0;
                    for (int entry = at + 12; entry + 4 <= at + size && asked < MaxNackedPerPacket; entry += 4)
                    {
                        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(entry));
                        ushort following = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(entry + 2));
                        Retransmit(track, sequence);
                        asked++;
                        for (int bit = 0; bit < 16 && asked < MaxNackedPerPacket; bit++)
                        {
                            if ((following & (1 << bit)) != 0)
                            {
                                Retransmit(track, unchecked((ushort)(sequence + bit + 1)));
                                asked++;
                            }
                        }
                    }
                }
            }
        }

        private MediaTrack SendingTrackOf(uint ssrc)
        {
            lock (_sync)
            {
                foreach (var track in _tracks)
                {
                    if (track.Sender != null && track.Sender.Ssrc == ssrc)
                        return track;
                }
                return null;
            }
        }

        private void RequestedKeyFrame(uint ssrc)
        {
            var track = SendingTrackOf(ssrc);
            if (track != null && !track.IsRejected)
                KeyFrameRequested?.Invoke(this, track);
        }

        // the packet as it went, protected as it was: of the same index of SRTP, the same bytes
        // the sequence numbers of one NACK packet acted on at most
        private const int MaxNackedPerPacket = 64;

        private void Retransmit(MediaTrack track, ushort sequence)
        {
            var sender = track.Sender;
            byte[] packet;
            int length;
            // copied under the source's lock into a buffer of the pool, sent out of it: the packets it numbers are not to wait
            // for these
            lock (sender)
            {
                if (!sender.TryRetransmit(sequence, out byte[] kept, out length))
                    return;
                packet = ArrayPool<byte>.Shared.Rent(length);
                Buffer.BlockCopy(kept, 0, packet, 0, length);
            }
            try
            {
                _agent.Send(packet, 0, length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(packet);
            }
        }

        #endregion // Receiving

        #region Sending

        private const int RtpHeaderLength = 12;

        /// <summary>
        /// Sends a payload of a track: of an RTP header of its source, of its next sequence number, the timestamp, marker and
        /// payload type given - one of the formats the answer took - protected by SRTP into a buffer of a pool. False of none
        /// sent: of no DTLS keys yet, of a track rejected, of a payload type not taken, or of the connection ended. The
        /// payload is the caller's again once it returns.
        /// </summary>
        public bool SendRtp(MediaTrack track, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            var sender = track.Sender ?? throw new ArgumentException("Of a track that receives: only one added to send, sends.", nameof(track));
            var srtp = _srtp;
            if (srtp == null || _closed || track.IsRejected || State == PeerConnectionState.Failed)
                return false;
            var format = track.GetFormat(payloadType);
            if (format == null)
                return false;

            int length = RtpHeaderLength + payload.Length;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(srtp.CalculateRequiredSrtpPayloadLength(length));
            try
            {
                // numbered and protected in one order, as SRTP's index of the source follows its sequence numbers
                lock (sender)
                {
                    ushort sequence = sender.NextSequence;
                    var header = buffer.AsSpan(0, RtpHeaderLength);
                    header[0] = 0x80;
                    header[1] = (byte)((marker ? 0x80 : 0) | (payloadType & 0x7F));
                    BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2), sequence);
                    BinaryPrimitives.WriteUInt32BigEndian(header.Slice(4), timestamp);
                    BinaryPrimitives.WriteUInt32BigEndian(header.Slice(8), sender.Ssrc);
                    payload.CopyTo(buffer.AsSpan(RtpHeaderLength));
                    if (srtp.ProtectRtp(buffer, length, out int protectedLength) != 0)
                        return false;
                    sender.NextSequence = unchecked((ushort)(sequence + 1));
                    sender.Sent(timestamp, payload.Length, format.ClockRate);
                    sender.Remember(sequence, buffer, protectedLength);
                    if (DropOutgoing?.Invoke(sequence) == true)
                        return true;
                    return _agent.Send(buffer, 0, protectedLength);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <inheritdoc cref="SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>
        public bool SendRtp(MediaTrack track, byte[] payload, int offset, int count, uint timestamp, bool marker, int payloadType)
            => SendRtp(track, new ReadOnlySpan<byte>(payload, offset, count), timestamp, marker, payloadType);

        // of the tests: a packet sent as lost, of its sequence number, to have the peer ask for it again
        internal Func<ushort, bool> DropOutgoing { get; set; }

        internal bool SendRtcp(ReadOnlySpan<byte> packet)
        {
            var srtp = _srtp;
            if (srtp == null || _closed)
                return false;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(srtp.CalculateRequiredSrtcpPayloadLength(packet.Length));
            try
            {
                packet.CopyTo(buffer);
                if (srtp.ProtectRtcp(buffer, packet.Length, out int length) != 0)
                    return false;
                return _agent.Send(buffer, 0, length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // of each track that sent, a sender report and its CNAME; of none, a receiver report; the blocks of the sources received
        // in the first of them (RFC 3550 6.1, 6.4)
        private void SendReports()
        {
            try
            {
                var blocks = new List<ReportBlock>();
                List<MediaTrack> sending;
                lock (_sync)
                {
                    foreach (var source in _statistics)
                    {
                        ReportBlock block = source.Value.TakeReport();
                        if (!block.HasData)
                            continue;
                        block.SSRC = source.Key;
                        blocks.Add(block);
                    }
                    sending = _tracks.Where(t => t.Sender != null && !t.IsRejected).ToList();
                }

                bool reported = false;
                foreach (var track in sending)
                {
                    var sender = track.Sender;
                    SenderReport report;
                    lock (sender)
                    {
                        if (!sender.HasSent)
                            continue;
                        report = new SenderReport
                        {
                            SSRC = sender.Ssrc,
                            NTPTimestamp = SenderReport.ToNTPTimestamp(DateTime.UtcNow),
                            RTPTimestamp = sender.TimestampNow(),
                            PacketCount = sender.PacketCount,
                            OctetCount = sender.OctetCount,
                        };
                    }
                    if (!reported)
                        report.Reports.AddRange(blocks.Take(RTCPUtilities.MaxReportBlocks));
                    reported = true;
                    SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateSenderReport(report), RTCPUtilities.CreateSourceDescription(sender.Ssrc, _cname)));
                }
                if (!reported)
                {
                    var receiverReport = new ReceiverReport { SSRC = _ssrc };
                    receiverReport.Reports.AddRange(blocks.Take(RTCPUtilities.MaxReportBlocks));
                    SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(receiverReport), RTCPUtilities.CreateSourceDescription(_ssrc, _cname)));
                }
            }
            catch (Exception ex)
            {
                Trace($"Report failed: {ex.Message}");
            }
        }

        // of each track that sent, its BYE (RFC 3550 6.6), in a compound packet that begins of a report as each does
        private void SendGoodbyes()
        {
            List<MediaTrack> sending;
            lock (_sync)
                sending = _tracks.Where(t => t.Sender != null && t.Sender.HasSent).ToList();
            foreach (var track in sending)
            {
                uint ssrc = track.Sender.Ssrc;
                SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = ssrc }), RTCPUtilities.CreateGoodbye(ssrc)));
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
                // its close_notify, which ends the session at the peer
                _dtlsTransport?.Close();
            }
            catch (Exception)
            {
            }
            _dtls?.Close();
            _agent?.Close();
            SetState(PeerConnectionState.Closed);
        }

        public void Dispose() => Close();
    }
}
