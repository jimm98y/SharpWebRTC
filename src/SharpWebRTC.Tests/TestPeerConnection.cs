using SharpRTCP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// A peer connection answering <see cref="TestOfferer"/> over this machine's loopback: ICE and DTLS connected, RTP received
    /// as it was sent, sender reports read and receiver reports sent back, Picture Loss Indications sent, a certificate not of the
    /// offer's fingerprint refused, and the peer's close_notify ending the session.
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
        public async Task ReceivesWhatTheOffererSends()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            var received = new ConcurrentQueue<(string Kind, int PayloadType, uint Ssrc, byte[] Payload)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Track.Kind, e.PayloadType, e.Ssrc, e.Buffer.Skip(12).Take(e.Count - 12).ToArray()));
            var senderReports = new ConcurrentQueue<SenderReport>();
            answerer.RtcpPacketReceived += (s, e) => { foreach (var report in e.SenderReports) senderReports.Enqueue(report); };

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
            Assert.AreEqual((offerer.VideoSsrc, 12000u, 5u), (report.Ssrc, report.RtpTimestamp, report.PacketCount));
            Assert.IsTrue(Math.Abs((report.NtpTime - ntp).TotalMilliseconds) < 1);

            // the receiver reports of the sources received, and a key frame asked for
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
            // the offer of another certificate's fingerprint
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
