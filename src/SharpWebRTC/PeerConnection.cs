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

    /// <summary>A media description of the offer that was accepted: its kind, its mid, and the formats the answer took of it.</summary>
    public sealed class MediaTrack
    {
        internal MediaTrack(string kind, string mid, IReadOnlyList<RtpFormat> formats)
        {
            Kind = kind;
            Mid = mid;
            Formats = formats;
        }

        /// <summary>"audio" or "video".</summary>
        public string Kind { get; }
        public string Mid { get; }
        public IReadOnlyList<RtpFormat> Formats { get; }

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

    /// <summary>A compound RTCP packet received, its SRTCP undone, and the sender reports of it.</summary>
    public sealed class RtcpPacketEventArgs : EventArgs
    {
        internal RtcpPacketEventArgs(byte[] buffer, int count, IReadOnlyList<SenderReport> senderReports, DateTime arrival)
        {
            Buffer = buffer;
            Count = count;
            SenderReports = senderReports;
            Arrival = arrival;
        }

        public byte[] Buffer { get; }
        public int Offset => 0;
        public int Count { get; }
        public IReadOnlyList<SenderReport> SenderReports { get; }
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

        /// <summary>How often a receiver report is sent: what keeps the sender from timing the session out, of no RTCP of ours.</summary>
        public TimeSpan ReceiverReportInterval { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>What it does, a line at a time, of anything given: of its ICE agent too, of none given it.</summary>
        public Action<string> Trace { get; set; }
    }

    /// <summary>
    /// A WebRTC peer connection (RFC 8829, 8834, 8835) that answers an offer to receive: of the media the offer sends, those of
    /// formats it takes. One ICE transport for all of them - BUNDLE (RFC 9143) and rtcp-mux (RFC 5761) - as WebRTC has it;
    /// its keys of DTLS-SRTP (RFC 5764) of a handshake whose peer certificate is the one the offer's fingerprint is of
    /// (RFC 8122).
    /// </summary>
    /// <remarks>
    /// The answerer's ICE agent is controlled, unless the offerer is ICE lite; lite itself, of its options, the answer says
    /// so. Its DTLS role is the client's, "active", unless the offer says it is the active one itself. A new offer of new ICE
    /// credentials restarts ICE (RFC 8445 9), the media and the DTLS association as they were. The peer's end-of-candidates -
    /// of the offer, or trickled - is the agent's. RTP and RTCP are handed up as they come, their SRTP undone; receiver reports
    /// go back once a second, and a Picture Loss Indication of <see cref="RequestKeyFrame"/>.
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
        private readonly uint _ssrc;
        private readonly string _cname;
        private readonly string _sessionId = ((ulong)DateTime.UtcNow.Ticks & 0x7FFFFFFFFFFFFFFF).ToString(CultureInfo.InvariantCulture);
        private int _sessionVersion = 2;

        private IceAgent _agent;
        private IceDatagramTransport _dtls;
        private DtlsTransport _dtlsTransport;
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

        /// <summary>The media the answer accepted.</summary>
        public IReadOnlyList<MediaTrack> Tracks { get { lock (_sync) return _tracks.ToList(); } }

        /// <summary>Its ICE agent, once the offer is answered.</summary>
        public IceAgent IceAgent => _agent;

        public event EventHandler<PeerConnectionState> StateChanged;

        /// <summary>A local candidate, as it is gathered: to be trickled to the peer, if the signalling does.</summary>
        public event EventHandler<IceCandidate> LocalCandidate;

        public event EventHandler<RtpPacketEventArgs> RtpPacketReceived;

        public event EventHandler<RtcpPacketEventArgs> RtcpPacketReceived;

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
            if (_options.Ice.Trace == null && _options.Trace != null)
                _options.Ice.Trace = message => _options.Trace("ICE: " + message);
            _agent = new IceAgent(_options.Ice);
            _agent.SetRemoteLite(remoteLite);
            _agent.CandidateGathered += (s, c) => LocalCandidate?.Invoke(this, c);
            _agent.DataReceived += OnIceData;
            _agent.StateChanged += OnIceStateChanged;
            _agent.SelectedPairChanged += (s, pair) => StartDtls();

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
        /// empty one - a browser's last - the peer has no more. One that comes before the offer is answered - a peer trickles as
        /// soon as it gathers - is kept until it is.
        /// </summary>
        public bool AddRemoteCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = "end-of-candidates";
            lock (_sync)
            {
                if (_agent == null || RemoteDescription == null)
                {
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
            DtlsTransport transport = peer.DoHandshake(out string error, _dtls);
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

            _reportTimer = new Timer(_ => SendReceiverReport(), null, _options.ReceiverReportInterval, _options.ReceiverReportInterval);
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

            if (RtcpUtils.IsRtcp(buffer.AsSpan(0, e.Count)))
            {
                if (srtp.UnprotectRtcp(buffer, e.Count, out int length) != 0)
                    return;
                var reports = RtcpUtils.ReadSenderReports(buffer.AsSpan(0, length));
                lock (_sync)
                {
                    foreach (var report in reports)
                    {
                        if (_statistics.TryGetValue(report.Ssrc, out var statistics))
                            statistics.RecordSenderReportArrival(report.CompactNtp);
                    }
                }
                RtcpPacketReceived?.Invoke(this, new RtcpPacketEventArgs(buffer, length, reports, arrival));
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

        #endregion // Receiving

        #region Sending

        private bool SendRtcp(byte[] packet)
        {
            var srtp = _srtp;
            if (srtp == null || _closed)
                return false;
            byte[] buffer = new byte[srtp.CalculateRequiredSrtcpPayloadLength(packet.Length)];
            Buffer.BlockCopy(packet, 0, buffer, 0, packet.Length);
            if (srtp.ProtectRtcp(buffer, packet.Length, out int length) != 0)
                return false;
            return _agent.Send(buffer, 0, length);
        }

        private void SendReceiverReport()
        {
            try
            {
                // a block of each source that sent something, and the CNAME a compound packet carries (RFC 3550 6.1)
                var receiverReport = new ReceiverReport { Ssrc = _ssrc };
                lock (_sync)
                {
                    foreach (var source in _statistics)
                    {
                        ReportBlock block = source.Value.TakeReport();
                        if (!block.HasData)
                            continue;
                        block.Ssrc = source.Key;
                        receiverReport.Reports.Add(block);
                    }
                }
                SendRtcp(RtcpUtils.CreateCompoundPacket(RtcpUtils.CreateReceiverReport(receiverReport), RtcpUtils.CreateSourceDescription(_ssrc, _cname)));
            }
            catch (Exception ex)
            {
                Trace($"Receiver report failed: {ex.Message}");
            }
        }

        /// <summary>Asks the senders of a track for a key frame: a Picture Loss Indication of each of its sources (RFC 4585 6.3.1).</summary>
        public bool RequestKeyFrame(MediaTrack track)
        {
            bool sent = false;
            foreach (uint ssrc in track.Ssrcs)
                sent |= SendRtcp(RtcpUtils.CreatePictureLossIndication(_ssrc, ssrc));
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
            _closed = true;
            _reportTimer?.Dispose();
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
