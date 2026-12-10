using SharpRTCP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// A peer connection answering <see cref="TestOfferer"/> over this machine's loopback: ICE and DTLS connected, RTP received
    /// as it was sent, sender reports read and receiver reports sent back, Picture Loss Indications sent, a certificate that
    /// doesn't match the offer's fingerprint refused, and the peer's close_notify ending the session.
    /// </summary>
    [TestClass]
    public class TestPeerConnection
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        private static async Task Until(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"Timed out waiting for {what}.");
                await Task.Delay(20);
            }
        }

        private static PeerConnection CreateAnswerer(ConcurrentQueue<string> trace) => new PeerConnection(new PeerConnectionOptions
        {
            Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled),
            Trace = trace.Enqueue,
        });

        private static async Task Connect(TestOfferer offerer, PeerConnection answerer, ConcurrentQueue<string> trace)
        {
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offerer.CreateOffer()));
            await Until(() => answerer.State == PeerConnectionState.Connected && offerer.IsConnected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        [TestMethod]
        [DataRow(true, 0, DisplayName = "of the sources signaled")]
        [DataRow(false, 3, DisplayName = "of the MID header extension")]
        public async Task TellsApartTwoVideosOfOnePayloadType(bool signalSsrcs, int midExtensionId)
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer { SecondVideo = true, SignalSsrcs = signalSsrcs, MidExtensionId = midExtensionId };
            using var answerer = CreateAnswerer(trace);
            var received = new ConcurrentQueue<(string Mid, uint Ssrc)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Track.Mid, e.Ssrc));

            await Connect(offerer, answerer, trace);
            CollectionAssert.AreEqual(new[] { "0", "1", "2" }, answerer.Tracks.Select(t => t.Mid).ToArray());
            var extmaps = answerer.LocalDescription.Media.SelectMany(m => m.GetAttributes("extmap")).ToList();
            if (midExtensionId == 0)
                Assert.AreEqual(0, extmaps.Count, "of an offer of no MID extension, none");
            else
                Assert.IsTrue(extmaps.Count == 3 && extmaps.All(e => e == "3 urn:ietf:params:rtp-hdrext:sdes:mid"), "the offer's MID extension, of its ID");

            // the MID only on the first packets, as a browser sends it: they bind the SSRC, and the rest carry no MID
            string first = midExtensionId != 0 ? "0" : null, second = midExtensionId != 0 ? "2" : null;
            for (int i = 0; i < 6; i++)
            {
                offerer.SendRtp(offerer.VideoSsrc, TestOfferer.VideoPayloadType, new byte[100], (uint)(3000 * i), true, i < 2 ? first : null);
                offerer.SendRtp(offerer.SecondVideoSsrc, TestOfferer.VideoPayloadType, new byte[100], (uint)(3000 * i), true, i < 2 ? second : null);
            }
            offerer.SendRtp(TestOfferer.AudioPayloadType, new byte[160], 160, false);

            await Until(() => received.Count >= 13, "the RTP\r\n" + string.Join("\r\n", trace));
            Assert.AreEqual(6, received.Count(r => r.Mid == "0" && r.Ssrc == offerer.VideoSsrc));
            Assert.AreEqual(6, received.Count(r => r.Mid == "2" && r.Ssrc == offerer.SecondVideoSsrc));
            Assert.AreEqual(1, received.Count(r => r.Mid == "1" && r.Ssrc == offerer.AudioSsrc));
            Assert.AreEqual(13, received.Count, "none of another track");
            CollectionAssert.AreEqual(new[] { offerer.SecondVideoSsrc }, answerer.Tracks[2].Ssrcs.ToArray());
        }

        [TestMethod]
        public async Task ReceivesWhatTheOffererSends()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            var received = new ConcurrentQueue<(string Kind, int PayloadType, uint Ssrc, byte[] Payload)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Track.Kind, e.PayloadType, e.Ssrc, e.Buffer.Skip(e.PayloadOffset).Take(e.PayloadCount).ToArray()));
            var senderReports = new ConcurrentQueue<SenderReport>();
            answerer.RtcpPacketReceived += (s, e) => { foreach (var report in e.SenderReports) senderReports.Enqueue(new SenderReport { SSRC = report.SSRC, NTPTimestamp = report.NTPTimestamp, RTPTimestamp = report.RTPTimestamp, PacketCount = report.PacketCount, OctetCount = report.OctetCount }); };

            await Connect(offerer, answerer, trace);

            byte[] frame = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
            for (int i = 0; i < 5; i++)
                offerer.SendRtp(TestOfferer.VideoPayloadType, frame, (uint)(3000 * i), true);
            byte[] sound = Enumerable.Repeat((byte)0x7F, 160).ToArray();
            offerer.SendRtp(TestOfferer.AudioPayloadType, sound, 160, false);
            var ntp = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
            offerer.SendSenderReport(offerer.VideoSsrc, ntp, 12000, 5);

            await Until(() => received.Count(r => r.Kind == "video") >= 5 && received.Any(r => r.Kind == "audio"), "the RTP\r\n" + string.Join("\r\n", trace));
            var video = received.First(r => r.Kind == "video");
            Assert.AreEqual((TestOfferer.VideoPayloadType, offerer.VideoSsrc), (video.PayloadType, video.Ssrc));
            CollectionAssert.AreEqual(frame, video.Payload);
            var audio = received.First(r => r.Kind == "audio");
            Assert.AreEqual(TestOfferer.AudioPayloadType, audio.PayloadType);
            CollectionAssert.AreEqual(sound, audio.Payload);

            await Until(() => !senderReports.IsEmpty, "the sender report");
            var report = senderReports.Single();
            Assert.AreEqual((offerer.VideoSsrc, 12000u, 5u), (report.SSRC, report.RTPTimestamp, report.PacketCount));
            Assert.IsTrue(Math.Abs((report.NTPTime - ntp).TotalMilliseconds) < 1);

            // receiver reports for the SSRCs received, and a key frame request
            await Until(() => offerer.ReceiverReportSources.Contains(offerer.VideoSsrc), "a receiver report of the video");
            Assert.IsTrue(answerer.RequestKeyFrame(answerer.Tracks.Single(t => t.Kind == "video")));
            await Until(() => offerer.PictureLossIndications.Contains(offerer.VideoSsrc), "the Picture Loss Indication");
        }

        [TestMethod]
        public async Task RefusesACertificateNotOfTheOffersFingerprint()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            // the offer carries the fingerprint of a different certificate
            offerer.Fingerprint = string.Join(":", Enumerable.Repeat("AB", 32));

            offerer.SetAnswer(await answerer.CreateAnswerAsync(offerer.CreateOffer()));

            await Until(() => answerer.State == PeerConnectionState.Failed, "the answerer to refuse the handshake\r\n" + string.Join("\r\n", trace));
            Assert.IsTrue(trace.Any(line => line.Contains("not of the offer's fingerprint")));
        }

        [TestMethod]
        public async Task ClosesAsThePeerLeaves()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            await Connect(offerer, answerer, trace);

            offerer.CloseDtls();

            await Until(() => answerer.State == PeerConnectionState.Closed, "the close_notify to close the connection");
        }
    }
}
