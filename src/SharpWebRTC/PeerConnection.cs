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

    /// <summary>The direction of a media description (RFC 8866 6.7), from this connection's side.</summary>
    public enum MediaDirection
    {
        SendRecv,
        SendOnly,
        RecvOnly,
        Inactive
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
            Direction = direction;
            Sender = sender;
            LocalFormats = localFormats;
        }

        /// <summary>"audio" or "video".</summary>
        public string Kind { get; }

        /// <summary>Its media description's: of one added, null until it is offered or answers one.</summary>
        public string Mid { get; internal set; }

        /// <summary>
        /// Its formats: of one added, those given until negotiated; then those negotiated, of the payload types of the offer -
        /// of one that answered, the offerer's, which it is to send of.
        /// </summary>
        public IReadOnlyList<RtpFormat> Formats { get; internal set; }

        /// <summary>The direction this connection asks for it, in the descriptions it writes.</summary>
        public MediaDirection Direction { get; internal set; }

        /// <summary>The direction last negotiated of it: null until its offer is answered; of one rejected, inactive.</summary>
        public MediaDirection? CurrentDirection { get; internal set; }

        /// <summary>Whether it is negotiated to send: sendrecv or sendonly, and not rejected.</summary>
        public bool IsSending => !IsRejected && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.SendOnly);

        /// <summary>Whether it is negotiated to receive: sendrecv or recvonly, and not rejected.</summary>
        public bool IsReceiving => !IsRejected && (CurrentDirection == MediaDirection.SendRecv || CurrentDirection == MediaDirection.RecvOnly);

        /// <summary>The source of the packets it sends, of its own from the first, whether it sends yet or not.</summary>
        public uint LocalSsrc => Sender?.Ssrc ?? 0;

        /// <summary>Of one offered, whether the answer rejected it: of its port 0, of none of its formats, or of no direction left.</summary>
        public bool IsRejected { get; internal set; }

        internal RtpSender Sender { get; }

        // of one added, the formats given, which an offer's are matched against; null of one the offer made
        internal IReadOnlyList<RtpFormat> LocalFormats { get; }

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
        // of each RTP packet, its track: of the descriptions last negotiated, swapped whole of each new one
        private volatile RtpDemux _demux = RtpDemux.Empty;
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

            var remote = SessionDescription.Parse(offer);
            var transport = remote.Media.FirstOrDefault(m => m.Port != 0) ?? throw new ArgumentException("The offer has no media.", nameof(offer));
            var (ufrag, password, fingerprint) = ReadTransport(remote, transport, "offer", nameof(offer));
            bool remoteLite = remote.HasAttribute("ice-lite");
            bool again = RemoteDescription != null;

            List<Answered> answered;
            IReadOnlyList<IceCandidate> candidates;
            if (!again)
            {
                SetRemoteFingerprint(fingerprint);
                // RFC 8842 5.3: "active" of the offer leaves the answerer passive, the DTLS server; else - "actpass", "passive" -
                // the answerer is the client
                string setup = remote.GetAttribute(transport, "setup") ?? "actpass";
                _isDtlsClient = setup != "active";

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

                    // of each media description taken, its track - one added, or one made of it to receive - in the offer's
                    // order; the tracks added that took none after them, to be offered later
                    var negotiated = new List<MediaTrack>();
                    foreach (var a in answered.Where(a => a != null))
                    {
                        if (a.Track == null)
                            a.Track = new MediaTrack(a.Media.Kind, a.Media.Mid, a.Formats, MediaDirection.RecvOnly, NewSender());
                        a.Track.Mid = a.Media.Mid;
                        a.Track.Formats = a.Formats;
                        a.Track.CurrentDirection = a.Direction;
                        negotiated.Add(a.Track);
                    }
                    var rest = _tracks.Where(t => !negotiated.Contains(t)).ToList();
                    _tracks.Clear();
                    _tracks.AddRange(negotiated);
                    _tracks.AddRange(rest);
                    _demux = RtpDemux.Create(Received(answered));
                }
                candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // a later offer: of new ICE credentials, a restart; of the media and the DTLS association as they were
                int space = fingerprint.IndexOf(' ');
                if (!string.Equals(fingerprint.Substring(space + 1).Trim(), _remoteFingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("The offer is of another fingerprint: a new DTLS association is not done.");

                List<MediaTrack> tracks;
                lock (_sync)
                    tracks = _tracks.ToList();
                answered = Match(remote, tracks);
                // the media as they were: each media description taken of the track negotiated of it, in the same order
                var taken = answered.Where(a => a != null).Select(a => a.Track).ToList();
                if (taken.Contains(null) || !taken.SequenceEqual(tracks.Where(t => t.CurrentDirection != null)))
                    throw new NotSupportedException("The offer is of other media than the first: only ICE is renegotiated.");

                if (remoteLite && _agent.IsLite)
                    throw new NotSupportedException("The offerer is ICE lite, and so is this answerer: neither would check a pair.");
                // of the same media, their formats and directions as the offer has them now, and what it signals of their
                // sources and their MID extension
                lock (_sync)
                {
                    foreach (var a in answered.Where(a => a != null))
                    {
                        a.Track.Formats = a.Formats;
                        a.Track.CurrentDirection = a.Direction;
                    }
                    _demux = RtpDemux.Create(Received(answered), _demux);
                }
                _agent.SetRemoteLite(remoteLite);
                if (_agent.SetRemoteCredentials(ufrag, password))
                    Trace("ICE restart of the offer");
                AddRemoteCandidates(remote);
                _sessionVersion++;
                candidates = _agent.LocalCandidates;
            }

            RemoteDescription = remote;
            LocalDescription = WriteDescription(AnswerSections(remote, answered), candidates);
            if (!again)
                Begin(remote, ufrag, password);
            return LocalDescription.ToString();
        }

        // the ICE credentials and the fingerprint of a description, of its first media description that is not rejected
        private static (string Ufrag, string Password, string Fingerprint) ReadTransport(SessionDescription remote, MediaDescription transport, string what, string parameter)
        {
            string ufrag = remote.GetAttribute(transport, "ice-ufrag");
            string password = remote.GetAttribute(transport, "ice-pwd");
            string fingerprint = remote.GetAttribute(transport, "fingerprint");
            if (ufrag == null || password == null || fingerprint == null)
                throw new ArgumentException($"The {what} has no ICE credentials, or no fingerprint.", parameter);
            return (ufrag, password, fingerprint);
        }

        private void SetRemoteFingerprint(string fingerprint)
        {
            int space = fingerprint.IndexOf(' ');
            _remoteFingerprintAlgorithm = fingerprint.Substring(0, space).Trim();
            _remoteFingerprint = fingerprint.Substring(space + 1).Trim().ToUpperInvariant();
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
            public MediaDirection Direction;
        }

        /// <summary>
        /// Of each media description of the offer, what the answer takes of it, of null rejected: the track negotiated of its
        /// mid; else the first track added and not negotiated, of its kind, of a format of it and of a direction left; else, of
        /// one the offer sends, a track to be made of it, of the formats the options accept.
        /// </summary>
        private List<Answered> Match(SessionDescription offer, IReadOnlyList<MediaTrack> tracks)
        {
            var answered = new List<Answered>();
            var used = new HashSet<MediaTrack>();
            foreach (var media in offer.Media)
            {
                if (media.Port == 0 || (media.Kind != "audio" && media.Kind != "video") || media.Protocol == null || !media.Protocol.Contains("RTP"))
                {
                    answered.Add(null);
                    continue;
                }
                // of this side, what the offer leaves it: of an offer that sends, to receive
                var offered = Reverse(ParseDirection(media.GetDirection(offer)));
                var formats = media.GetFormats();

                Answered match = null;
                var negotiated = tracks.FirstOrDefault(t => !used.Contains(t) && t.CurrentDirection != null && t.Kind == media.Kind && t.Mid == media.Mid);
                if (negotiated != null)
                {
                    match = Take(negotiated, media, formats, offered);
                }
                else
                {
                    foreach (var added in tracks.Where(t => !used.Contains(t) && t.CurrentDirection == null && t.Mid == null && t.Kind == media.Kind))
                    {
                        match = Take(added, media, formats, offered);
                        if (match != null && match.Direction != MediaDirection.Inactive)
                            break;
                        match = null;
                    }
                    if (match == null && Receives(offered))
                    {
                        var accepted = formats.Where(f => _options.AcceptFormat(media.Kind, f)).ToList();
                        if (accepted.Count > 0)
                            match = new Answered { Media = media, Formats = accepted, Direction = MediaDirection.RecvOnly };
                    }
                }
                if (match?.Track != null)
                    used.Add(match.Track);
                answered.Add(match);
            }
            return answered;
        }

        // of a track and a media description of the offer: the offer's formats of the track's - of one the offer made, those
        // the options accept - and the direction left; of no format, null
        private Answered Take(MediaTrack track, MediaDescription media, List<RtpFormat> offered, MediaDirection direction)
        {
            var formats = track.LocalFormats == null
                ? offered.Where(f => _options.AcceptFormat(media.Kind, f)).ToList()
                : offered.Where(f => track.LocalFormats.Any(local => IsSameCodec(local, f))).ToList();
            if (formats.Count == 0)
                return null;
            return new Answered { Media = media, Track = track, Formats = formats, Direction = Intersect(track.Direction, direction) };
        }

        // of the name, the clock rate and the channels; of H.264, of the packetization mode too (RFC 6184 8.1), which is
        // another payload format
        private static bool IsSameCodec(RtpFormat local, RtpFormat offered)
        {
            if (!string.Equals(local.Name, offered.Name, StringComparison.OrdinalIgnoreCase) || local.ClockRate != offered.ClockRate || local.Channels != offered.Channels)
                return false;
            if (!string.Equals(local.Name, "H264", StringComparison.OrdinalIgnoreCase))
                return true;
            return PacketizationMode(local) == PacketizationMode(offered);
        }

        private static string PacketizationMode(RtpFormat format) => format.GetParameters().TryGetValue("packetization-mode", out string mode) ? mode : "0";

        // the tracks the answer receives, each of its media description of the offer
        private static IEnumerable<(MediaTrack, MediaDescription)> Received(IEnumerable<Answered> answered)
            => answered.Where(a => a != null && Receives(a.Direction)).Select(a => (a.Track, a.Media)).ToList();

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
        /// A track, before the offer or the answer: of the kind - "audio", "video" - the direction asked for, and its formats, in
        /// the order of preference, each of a payload type of its own across the tracks. Offered, of a media description of its
        /// own; or answering, of the first media description of the offer of its kind and of a format of its - of the name,
        /// clock rate and channels, and of H.264 its packetization mode - that no other track took, and of a direction left of
        /// the offer's and its own. Of video, of no feedback given, "nack", "nack pli" and "ccm fir" are offered of each format.
        /// </summary>
        public MediaTrack AddTrack(string kind, MediaDirection direction, params RtpFormat[] formats)
        {
            if (kind != "audio" && kind != "video")
                throw new ArgumentException("A track is of audio or of video.", nameof(kind));
            if (formats == null || formats.Length == 0)
                throw new ArgumentException("A track is of one format at least.", nameof(formats));
            lock (_sync)
            {
                if (_agent != null)
                    throw new InvalidOperationException("The tracks are added before the offer or the answer.");
                var used = new HashSet<int>(_tracks.SelectMany(t => t.Formats).Select(f => f.PayloadType));
                foreach (var format in formats)
                {
                    if (format.PayloadType < 0 || format.PayloadType > 127 || !used.Add(format.PayloadType))
                        throw new ArgumentException($"The payload type {format.PayloadType} is not one of its own.", nameof(formats));
                    if (format.ClockRate <= 0 || string.IsNullOrEmpty(format.Name))
                        throw new ArgumentException($"The format of {format.PayloadType} has no name or no clock rate.", nameof(formats));
                }

                var given = formats.ToList();
                var track = new MediaTrack(kind, null, given, direction, NewSender(), given);
                _tracks.Add(track);
                return track;
            }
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
            while (ssrc == 0 || ssrc == _ssrc || _tracks.Any(t => t.LocalSsrc == ssrc));
            return new RtpSender(ssrc, BinaryPrimitives.ReadUInt16LittleEndian(random.AsSpan(4)), _options.RetransmissionHistory, _options.MaxRetransmissionsPerSecond);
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
                // of each track, a mid of its own, of its place
                foreach (var track in _tracks.Where(t => t.Mid == null))
                {
                    int next = 0;
                    while (_tracks.Any(t => t.Mid == next.ToString(CultureInfo.InvariantCulture)))
                        next++;
                    track.Mid = next.ToString(CultureInfo.InvariantCulture);
                }
                // RFC 8445 6.1.1: the offerer controls, unless it is lite
                _options.Ice.Role = _options.Ice.Lite ? IceRole.Controlled : IceRole.Controlling;
                CreateAgent();
            }
            var candidates = await _agent.GatherCandidatesAsync(cancellationToken).ConfigureAwait(false);
            LocalDescription = WriteDescription(OfferSections(), candidates);
            return LocalDescription.ToString();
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
            var (ufrag, password, fingerprint) = ReadTransport(remote, transport, "answer", nameof(answer));
            SetRemoteFingerprint(fingerprint);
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
            var received = new List<(MediaTrack, MediaDescription)>();
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                var media = remote.Media.FirstOrDefault(m => m.Mid == track.Mid) ?? (i < remote.Media.Count ? remote.Media[i] : null);
                // of the answerer's direction, the one left of this side's: of none left, rejected as of its port 0
                var negotiated = media == null ? MediaDirection.Inactive : Intersect(track.Direction, Reverse(ParseDirection(media.GetDirection(remote))));
                var taken = media == null || media.Port == 0 || negotiated == MediaDirection.Inactive
                    ? new List<RtpFormat>()
                    : media.GetFormats().Where(f => track.Formats.Any(o => o.PayloadType == f.PayloadType)).ToList();
                if (taken.Count == 0)
                {
                    track.IsRejected = true;
                    track.CurrentDirection = MediaDirection.Inactive;
                    Trace($"The answer rejects {track.Kind} {track.Mid}");
                    continue;
                }
                track.Formats = taken;
                track.CurrentDirection = negotiated;
                if (Receives(negotiated))
                    received.Add((track, media));
                accepted++;
            }
            if (accepted == 0)
                throw new NotSupportedException("The answer rejects every track.");

            lock (_sync)
                _demux = RtpDemux.Create(received);
            RemoteDescription = remote;
            _agent.SetRemoteLite(remoteLite);
            Begin(remote, ufrag, password);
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
            public Func<RtpFormat, IEnumerable<string>> Feedback;
            public string Setup;
            public MediaDirection Direction;
            public bool ReducedSize;
            // of the MID header extension, its "a=extmap" ID; 0 of none
            public int MidExtensionId;
            // of one that sends, its source and its "a=msid"
            public MediaTrack Track;
        }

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

        // the ID this connection offers the MID header extension of, of a media description it receives
        private const int OfferedMidExtensionId = 1;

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

        // of each track, its media description: its DTLS "actpass"; of video, of no feedback given, NACK, PLI and FIR
        private List<MediaSection> OfferSections()
        {
            List<MediaTrack> tracks;
            lock (_sync)
                tracks = _tracks.ToList();
            return tracks.Select(track => new MediaSection
            {
                Kind = track.Kind,
                Protocol = "UDP/TLS/RTP/SAVPF",
                Mid = track.Mid,
                Formats = track.Formats,
                Feedback = format => format.Feedback.Count > 0 || track.Kind != "video" ? (IEnumerable<string>)format.Feedback : new[] { "nack", "nack pli", "ccm fir" },
                Setup = "actpass",
                Direction = track.Direction,
                MidExtensionId = Receives(track.Direction) ? OfferedMidExtensionId : 0,
                Track = track,
            }).ToList();
        }

        // of each media description of the offer, the answer's: of what was taken of it, its track's formats and direction; the
        // rest rejected
        private List<MediaSection> AnswerSections(SessionDescription offer, List<Answered> answered)
        {
            return offer.Media.Select((media, i) => answered[i] is Answered a
                ? new MediaSection
                {
                    Kind = media.Kind,
                    Protocol = media.Protocol,
                    Mid = media.Mid,
                    Formats = a.Formats,
                    Feedback = format => AnswerFeedback(format, a.Direction),
                    Setup = _isDtlsClient ? "active" : "passive",
                    Direction = a.Direction,
                    ReducedSize = media.HasAttribute("rtcp-rsize"),
                    // of the offer's header extensions, the MID alone, of the offer's ID (RFC 8285 6), of one it receives
                    MidExtensionId = Receives(a.Direction) ? RtpDemux.ExtensionId(media, RtpDemux.MidExtensionUri) : 0,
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
        private static IEnumerable<string> AnswerFeedback(RtpFormat format, MediaDirection direction)
        {
            return format.Feedback.Where(type =>
                type == "nack pli" ? Receives(direction) || Sends(direction)
                : (type == "nack" || type == "ccm fir") && Sends(direction)).ToList();
        }

        private SessionDescription WriteDescription(IReadOnlyList<MediaSection> sections, IReadOnlyList<IceCandidate> candidates)
        {
            var description = new SessionDescription();
            description.Lines.Add(new SdpLine('v', "0"));
            // one session, its version up of each answer (RFC 8866 5.2)
            description.Lines.Add(new SdpLine('o', $"- {_sessionId} {_sessionVersion.ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1"));
            description.Lines.Add(new SdpLine('s', "-"));
            description.Lines.Add(new SdpLine('t', "0 0"));
            if (_agent.IsLite)
                description.Lines.Add(SdpLine.Attribute("ice-lite"));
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
            media.FormatIds.AddRange(section.Formats.Select(f => f.PayloadType.ToString(CultureInfo.InvariantCulture)));
            media.Lines.Add(new SdpLine('c', "IN IP4 0.0.0.0"));
            media.Lines.Add(SdpLine.Attribute("rtcp", "9 IN IP4 0.0.0.0"));
            media.Lines.Add(SdpLine.Attribute("ice-ufrag", _agent.LocalUfrag));
            media.Lines.Add(SdpLine.Attribute("ice-pwd", _agent.LocalPassword));
            media.Lines.Add(SdpLine.Attribute("ice-options", "trickle"));
            media.Lines.Add(SdpLine.Attribute("fingerprint", "sha-256 " + LocalFingerprint));
            media.Lines.Add(SdpLine.Attribute("setup", section.Setup));
            if (section.Mid != null)
                media.Lines.Add(SdpLine.Attribute("mid", section.Mid));
            if (sends)
                media.Lines.Add(SdpLine.Attribute("msid", _streamId + " " + section.Track.Id));
            media.Lines.Add(SdpLine.Attribute(ToSdp(section.Direction)));
            media.Lines.Add(SdpLine.Attribute("rtcp-mux"));
            if (section.ReducedSize)
                media.Lines.Add(SdpLine.Attribute("rtcp-rsize"));
            if (section.MidExtensionId != 0)
                media.Lines.Add(SdpLine.Attribute("extmap", section.MidExtensionId.ToString(CultureInfo.InvariantCulture) + " " + RtpDemux.MidExtensionUri));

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

            if (sends)
            {
                // its source, and the stream and track it is of (RFC 5576, RFC 8830)
                string ssrc = section.Track.LocalSsrc.ToString(CultureInfo.InvariantCulture);
                media.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " cname:" + _cname));
                media.Lines.Add(SdpLine.Attribute("ssrc", ssrc + " msid:" + _streamId + " " + section.Track.Id));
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
                var track = _demux.Route(buffer.AsSpan(0, length));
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
            if (track != null && track.IsSending)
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
        /// sent: of no DTLS keys yet, of a track not negotiated to send - rejected, or of a direction that does not send - of
        /// a payload type not taken, or of the connection ended. The payload is the caller's again once it returns.
        /// </summary>
        public bool SendRtp(MediaTrack track, ReadOnlySpan<byte> payload, uint timestamp, bool marker, int payloadType)
        {
            if (track == null)
                throw new ArgumentNullException(nameof(track));
            var sender = track.Sender;
            var srtp = _srtp;
            if (sender == null || srtp == null || _closed || !track.IsSending || State == PeerConnectionState.Failed)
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
                    sending = _tracks.Where(t => t.Sender != null && t.IsSending).ToList();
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
