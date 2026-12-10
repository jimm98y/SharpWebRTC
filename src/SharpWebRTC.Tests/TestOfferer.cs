using Org.BouncyCastle.Tls;
using SharpICE;
using SharpRTCP;
using SharpSRTP.DTLS;
using SharpSRTP.DTLSSRTP;
using SharpSRTP.SRTP;
using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// The peer the tests answer: a WebRTC offerer such as a gateway (its ICE agent controlling, and the DTLS server for an
    /// "actpass" offer) that sends H.264, PCMU and sender reports protected by SRTP, and reads the receiver reports that come
    /// back. Built on SharpICE and SharpSRTP, as the answerer is, but playing the other side of each.
    /// </summary>
    internal sealed class TestOfferer : IDisposable
    {
        public const int VideoPayloadType = 96;
        public const int AudioPayloadType = 0;

        private readonly IceAgent _ice;
        private readonly SharpDTLS.TransportCertificate _certificate;
        private IceDatagramTransport _dtls;
        private IDtlsTransport _dtlsTransport;
        private Thread _dtlsThread;
        private ISrtpContext _srtp;
        private string _answerFingerprint;
        // per SSRC, starting at 0, which a sender's random first sequence number can also be: SRTP's replay window once refused it
        private readonly ConcurrentDictionary<uint, ushort> _sequences = new ConcurrentDictionary<uint, ushort>();

        /// <summary>Uses the ICE options given (lite, or TCP), or else the loopback options, controlling.</summary>
        public TestOfferer(IceAgentOptions ice = null)
        {
            _ice = new IceAgent(ice ?? LoopbackIce(IceRole.Controlling));
            _ice.DataReceived += OnData;
            _ice.SelectedPairChanged += (s, pair) => StartDtls();
            _certificate = DtlsCertificateUtils.GenerateECDSACertificate("Offerer", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
            Fingerprint = DtlsCertificateUtils.Fingerprint(_certificate.Certificate);
        }

        /// <summary>ICE options that use only this machine's loopback.</summary>
        public static IceAgentOptions LoopbackIce(IceRole role) => new IceAgentOptions
        {
            Role = role,
            IncludeLoopback = true,
            AddressFilter = address => IPAddress.IsLoopback(address) && address.AddressFamily == AddressFamily.InterNetwork,
        };

        public IceAgent Ice => _ice;

        /// <summary>Whether its offer says its candidates are complete: "a=end-of-candidates".</summary>
        public bool EndOfCandidates { get; set; }

        /// <summary>Restarts its ICE: the next offer carries new credentials.</summary>
        public void RestartIce() => _ice.Restart();

        public uint VideoSsrc { get; } = 0x11111111;
        public uint AudioSsrc { get; } = 0x22222222;
        public uint SecondVideoSsrc { get; } = 0x33333333;

        /// <summary>Whether it offers a second video with mid "2" and the first video's payload type, as a browser offers two cameras.</summary>
        public bool SecondVideo { get; set; }

        /// <summary>Whether its offer signals the SSRC of each media description with "a=ssrc".</summary>
        public bool SignalSsrcs { get; set; }

        /// <summary>The ID of the MID header extension its offer gives in each media description; 0 for none.</summary>
        public int MidExtensionId { get; set; }

        /// <summary>The fingerprint of its certificate; set a different one in the offer to have the answerer refuse it.</summary>
        public string Fingerprint { get; set; }

        /// <summary>Whether the DTLS handshake is done and its keys are in use for SRTP.</summary>
        public bool IsConnected => _srtp != null;

        /// <summary>Whether the DTLS handshake failed because the peer refused it.</summary>
        public bool HandshakeFailed { get; private set; }

        /// <summary>The SSRCs in the answerer's receiver reports, read after its SRTCP is unprotected.</summary>
        public ConcurrentQueue<uint> ReceiverReportSources { get; } = new ConcurrentQueue<uint>();

        /// <summary>The answerer's Picture Loss Indications: the SSRC each one asks for a key frame on.</summary>
        public ConcurrentQueue<uint> PictureLossIndications { get; } = new ConcurrentQueue<uint>();

        public string CreateOffer()
        {
            var candidates = _ice.GatherCandidatesAsync().GetAwaiter().GetResult();
            var sb = new StringBuilder();
            sb.Append("v=0\r\no=- 1 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1" + (SecondVideo ? " 2" : "") + "\r\n");
            if (_ice.IsLite)
                sb.Append("a=ice-lite\r\n");
            const string video = "a=rtpmap:96 H264/90000\r\na=rtcp-fb:96 nack pli\r\na=fmtp:96 profile-level-id=42e01f;packetization-mode=1\r\n";
            AppendMedia(sb, "video", "0", VideoPayloadType, VideoSsrc, video, candidates);
            AppendMedia(sb, "audio", "1", AudioPayloadType, AudioSsrc, "a=rtpmap:0 PCMU/8000\r\n", null);
            if (SecondVideo)
                AppendMedia(sb, "video", "2", VideoPayloadType, SecondVideoSsrc, video, null);
            return sb.ToString();
        }

        private void AppendMedia(StringBuilder sb, string kind, string mid, int payloadType, uint ssrc, string formats, System.Collections.Generic.IReadOnlyList<IceCandidate> candidates)
        {
            sb.Append($"m={kind} 9 UDP/TLS/RTP/SAVPF {payloadType}\r\nc=IN IP4 0.0.0.0\r\n");
            sb.Append($"a=ice-ufrag:{_ice.LocalUfrag}\r\na=ice-pwd:{_ice.LocalPassword}\r\n");
            sb.Append($"a=fingerprint:sha-256 {Fingerprint}\r\na=setup:actpass\r\na=mid:{mid}\r\na=sendonly\r\na=rtcp-mux\r\n");
            if (MidExtensionId != 0)
                sb.Append($"a=extmap:{MidExtensionId} urn:ietf:params:rtp-hdrext:sdes:mid\r\n");
            sb.Append(formats);
            if (SignalSsrcs)
                sb.Append($"a=ssrc:{ssrc} cname:offerer\r\n");
            foreach (var candidate in candidates ?? Array.Empty<IceCandidate>())
                sb.Append("a=").Append(candidate).Append("\r\n");
            if (candidates != null && EndOfCandidates)
                sb.Append("a=end-of-candidates\r\n");
        }

        public void SetAnswer(string answer)
        {
            var sdp = SessionDescription.Parse(answer);
            var media = sdp.Media.First(m => m.Port != 0);
            _answerFingerprint = sdp.GetAttribute(media, "fingerprint").Split(' ')[1];
            Assert.AreEqual("active", sdp.GetAttribute(media, "setup"), "the answerer of an actpass offer is the DTLS client");
            _ice.SetRemoteLite(sdp.HasAttribute("ice-lite"));
            _ice.SetRemoteCredentials(sdp.GetAttribute(media, "ice-ufrag"), sdp.GetAttribute(media, "ice-pwd"));
            foreach (string candidate in sdp.Media.SelectMany(m => m.GetAttributes("candidate")))
                _ice.AddRemoteCandidate(candidate);
            _ice.Start();
        }

        private void StartDtls()
        {
            if (_dtlsThread != null)
                return;
            _dtls = new IceDatagramTransport(_ice);
            _dtlsThread = new Thread(() =>
            {
                var server = new DtlsSrtpServer(_certificate) { ForceDisableMKI = true };
                server.OnSessionStarted += (s, e) =>
                {
                    Assert.AreEqual(_answerFingerprint, DtlsCertificateUtils.Fingerprint(e.PeerCertificate), "the answerer's certificate is the one of its answer");
                    _srtp = new ThreadSafeSrtpSessionContext(e.Context);
                };
                _dtlsTransport = server.DoHandshake(out string error, _dtls);
                HandshakeFailed = _dtlsTransport == null;
            }) { IsBackground = true };
            _dtlsThread.Start();
        }

        private void OnData(object sender, IceDataReceivedEventArgs e)
        {
            byte first = e.Buffer[e.Offset];
            if (IceDatagramTransport.IsDtls(first))
            {
                _dtls?.Enqueue(e.Buffer, e.Offset, e.Count);
                return;
            }
            var srtp = _srtp;
            if (srtp == null || !RTCPUtilities.IsRTCP(e.Buffer.AsSpan(e.Offset, e.Count)))
                return;
            byte[] packet = e.Buffer.Skip(e.Offset).Take(e.Count).ToArray();
            if (srtp.UnprotectRtcp(packet, packet.Length, out int length) != 0)
                return;
            foreach (var (reporter, block) in RTCPUtilities.ReadReportBlocks(packet.AsSpan(0, length)))
                ReceiverReportSources.Enqueue(block.SSRC);
            foreach (var (at, size) in RTCPUtilities.SplitCompoundPacket(packet.AsSpan(0, length)))
            {
                // a Picture Loss Indication: its packet type with FMT 1, and the SSRC it asks for a key frame on
                if (packet[at + 1] == PacketType.PayloadFeedback && (packet[at] & 0x1F) == 1 && size >= 12)
                    PictureLossIndications.Enqueue(BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(at + 8)));
            }
        }

        private void SendProtected(byte[] packet, bool rtcp)
        {
            var srtp = _srtp ?? throw new InvalidOperationException("Not connected.");
            byte[] buffer = new byte[(rtcp ? srtp.CalculateRequiredSrtcpPayloadLength(packet.Length) : srtp.CalculateRequiredSrtpPayloadLength(packet.Length))];
            Buffer.BlockCopy(packet, 0, buffer, 0, packet.Length);
            int result = rtcp ? srtp.ProtectRtcp(buffer, packet.Length, out int length) : srtp.ProtectRtp(buffer, packet.Length, out length);
            Assert.AreEqual(0, result);
            Assert.IsTrue(_ice.Send(buffer, 0, length));
        }

        /// <summary>Sends an RTP packet with the given payload on the video's or the audio's SSRC, its sequence number counting up.</summary>
        public void SendRtp(int payloadType, byte[] payload, uint timestamp, bool marker)
            => SendRtp(payloadType == VideoPayloadType ? VideoSsrc : AudioSsrc, payloadType, payload, timestamp, marker);

        /// <summary>
        /// Sends an RTP packet on the given SSRC, with a sequence number counting up for that SSRC; when a MID is given, it is
        /// sent in a header extension too, in the one-byte form (RFC 8285 4.2) with the ID <see cref="MidExtensionId"/>.
        /// </summary>
        public void SendRtp(uint ssrc, int payloadType, byte[] payload, uint timestamp, bool marker, string mid = null)
        {
            byte[] extension = Array.Empty<byte>();
            if (mid != null)
            {
                // its element (the ID, the length minus one, the MID), padded to 32 bits
                byte[] value = Encoding.ASCII.GetBytes(mid);
                int words = (1 + value.Length + 3) / 4;
                extension = new byte[4 + 4 * words];
                BinaryPrimitives.WriteUInt16BigEndian(extension.AsSpan(0), 0xBEDE);
                BinaryPrimitives.WriteUInt16BigEndian(extension.AsSpan(2), (ushort)words);
                extension[4] = (byte)((MidExtensionId << 4) | (value.Length - 1));
                Buffer.BlockCopy(value, 0, extension, 5, value.Length);
            }
            byte[] packet = new byte[12 + extension.Length + payload.Length];
            packet[0] = (byte)(mid != null ? 0x90 : 0x80);
            packet[1] = (byte)((marker ? 0x80 : 0) | payloadType);
            ushort sequence = _sequences.AddOrUpdate(ssrc, 0, (key, last) => (ushort)(last + 1));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
            Buffer.BlockCopy(extension, 0, packet, 12, extension.Length);
            Buffer.BlockCopy(payload, 0, packet, 12 + extension.Length, payload.Length);
            SendProtected(packet, false);
        }

        /// <summary>Sends an RTP packet on the given SSRC, with a sequence number counting up for that SSRC and the given header extensions in the one-byte form.</summary>
        public ushort SendRtp(uint ssrc, int payloadType, byte[] payload, uint timestamp, bool marker, params (int Id, string Value)[] extensions)
            => SendRtp(ssrc, payloadType, payload, timestamp, marker, extensions.Select(e => (e.Id, Encoding.ASCII.GetBytes(e.Value))).ToArray());

        /// <summary>Like the overload that takes strings, but with the extensions' values as bytes.</summary>
        public ushort SendRtp(uint ssrc, int payloadType, byte[] payload, uint timestamp, bool marker, params (int Id, byte[] Value)[] extensions)
        {
            var elements = new System.Collections.Generic.List<byte>();
            foreach (var (id, bytes) in extensions)
            {
                elements.Add((byte)((id << 4) | (bytes.Length - 1)));
                elements.AddRange(bytes);
            }
            while (elements.Count % 4 != 0)
                elements.Add(0);
            byte[] packet = new byte[12 + 4 + elements.Count + payload.Length];
            packet[0] = 0x90;
            packet[1] = (byte)((marker ? 0x80 : 0) | payloadType);
            ushort sequence = _sequences.AddOrUpdate(ssrc, 0, (key, last) => (ushort)(last + 1));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12), 0xBEDE);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14), (ushort)(elements.Count / 4));
            elements.CopyTo(packet, 16);
            Buffer.BlockCopy(payload, 0, packet, 16 + elements.Count, payload.Length);
            SendProtected(packet, false);
            return sequence;
        }

        /// <summary>Sends a sender report for an SSRC: its NTP time at an RTP timestamp, and the number of packets sent on it.</summary>
        public void SendSenderReport(uint ssrc, DateTime ntpTime, uint rtpTimestamp, uint packetCount)
        {
            byte[] packet = new byte[28];
            packet[0] = 0x80;
            packet[1] = PacketType.SenderReport;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 6);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), ssrc);
            double seconds = (ntpTime - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), (uint)Math.Floor(seconds));
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), (uint)((seconds - Math.Floor(seconds)) * 4294967296.0));
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), rtpTimestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(20), packetCount);
            SendProtected(packet, true);
        }

        /// <summary>Ends the session as a departing peer does, with a DTLS close_notify.</summary>
        public void CloseDtls() => _dtlsTransport?.Close();

        public void Dispose()
        {
            try
            {
                _dtlsTransport?.Close();
            }
            catch (Exception)
            {
            }
            _dtls?.Close();
            _ice.Close();
        }
    }
}
