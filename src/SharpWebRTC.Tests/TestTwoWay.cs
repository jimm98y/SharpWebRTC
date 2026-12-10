using SharpRTCP;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// Media in both directions from the first offer and answer: tracks on either side that send and receive, an answerer's
    /// tracks added before the offer taking the media descriptions that match their kind and formats, an offerer that
    /// receives, and the directions that remain from what each side asks for.
    /// </summary>
    [TestClass]
    public class TestTwoWay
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

        private static PeerConnection Create(SharpICE.IceRole role, ConcurrentQueue<string> trace, string name) => new PeerConnection(new PeerConnectionOptions
        {
            Ice = TestOfferer.LoopbackIce(role),
            Trace = message => trace.Enqueue(name + ": " + message),
            ReportInterval = TimeSpan.FromMilliseconds(200),
        });

        private static async Task Connect(PeerConnection offerer, PeerConnection answerer, ConcurrentQueue<string> trace)
        {
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        private static RtpFormat H264(int payloadType) => new RtpFormat { PayloadType = payloadType, Name = "H264", ClockRate = 90000, Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f" };

        private static RtpFormat Opus(int payloadType) => new RtpFormat { PayloadType = payloadType, Name = "opus", ClockRate = 48000, Channels = 2 };

        [TestMethod]
        public async Task KeepsTheClientHelloComeBeforeThePairWasSelected()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            offerer.AddTrack("video", MediaDirection.SendRecv, H264(96));
            string answer = await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync());
            var started = DateTime.UtcNow;
            // the answerer's check is answered and its ClientHello sent before the offerer has the answer: if it were dropped,
            //  waiting for its retransmission would take another second
            await Until(() => trace.Any(l => l.StartsWith("answerer: DTLS handshake")), "the answerer's DTLS\r\n" + string.Join("\r\n", trace));
            await Task.Delay(100);
            offerer.SetAnswer(answer);
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
            Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromMilliseconds(900), $"connected of {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms\r\n" + string.Join("\r\n", trace));
        }

        private sealed class StatelessAnswers : SharpDTLS.TlsInspector
        {
            public int Count;
            // what a server sends before there is any connection: a HelloVerifyRequest or HelloRetryRequest
            public override byte[] OnHandshakeSending(SharpDTLS.TlsConnectionBase connection, bool isClient, int messageSeq, byte[] message)
            {
                if (connection == null && !isClient) System.Threading.Interlocked.Increment(ref Count);
                return message;
            }
        }

        [TestMethod, DoNotParallelize]
        public async Task SendsNoCookieOfTheAddressIceProved()
        {
            var answers = new StatelessAnswers();
            SharpDTLS.TlsInspector.Current = answers;
            try
            {
                var trace = new ConcurrentQueue<string>();
                using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
                using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
                offerer.AddTrack("video", MediaDirection.SendRecv, H264(96));
                await Connect(offerer, answerer, trace);
                Assert.AreEqual(0, answers.Count, "no HelloVerifyRequest or HelloRetryRequest");
            }
            finally { SharpDTLS.TlsInspector.Current = null; }
        }

        [TestMethod]
        public async Task SendsAndReceivesBothWays()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var offeredVideo = offerer.AddTrack("video", MediaDirection.SendRecv, H264(96));
            var offeredAudio = offerer.AddTrack("audio", MediaDirection.SendRecv, Opus(111));
            // with payload types of its own: the offer's are the ones negotiated
            var answeringVideo = answerer.AddTrack("video", MediaDirection.SendRecv, H264(100));
            var answeringAudio = answerer.AddTrack("audio", MediaDirection.SendRecv, Opus(120));
            Assert.IsNull(answeringVideo.Mid, "of no media description yet");

            var atOfferer = new ConcurrentQueue<(MediaTrack Track, uint Ssrc, int PayloadType)>();
            var atAnswerer = new ConcurrentQueue<(MediaTrack Track, uint Ssrc, int PayloadType)>();
            offerer.RtpPacketReceived += (s, e) => atOfferer.Enqueue((e.Track, e.Ssrc, e.PayloadType));
            answerer.RtpPacketReceived += (s, e) => atAnswerer.Enqueue((e.Track, e.Ssrc, e.PayloadType));
            var reportsAtOfferer = new ConcurrentQueue<uint>();
            var reportsAtAnswerer = new ConcurrentQueue<uint>();
            offerer.RtcpPacketReceived += (s, e) => { foreach (var r in e.SenderReports) reportsAtOfferer.Enqueue(r.SSRC); };
            answerer.RtcpPacketReceived += (s, e) => { foreach (var r in e.SenderReports) reportsAtAnswerer.Enqueue(r.SSRC); };

            await Connect(offerer, answerer, trace);

            CollectionAssert.AreEqual(new[] { answeringVideo, answeringAudio }, answerer.Tracks.ToArray(), "the tracks added, of the offer's media descriptions");
            Assert.AreEqual(("0", "1"), (answeringVideo.Mid, answeringAudio.Mid));
            Assert.AreEqual(96, answeringVideo.Formats.Single().PayloadType, "of the offer's payload type");
            Assert.AreEqual(111, answeringAudio.Formats.Single().PayloadType);
            foreach (var track in new[] { offeredVideo, offeredAudio, answeringVideo, answeringAudio })
            {
                Assert.AreEqual(MediaDirection.SendRecv, track.CurrentDirection, track.ToString());
                Assert.IsTrue(track.IsSending && track.IsReceiving, track.ToString());
            }

            // the answer describes what it sends: its SSRCs and streams, and the feedback it also answers with
            var answer = answerer.LocalDescription;
            Assert.IsNotNull(answer.GetAttribute("msid-semantic"));
            var video = answer.Media[0];
            Assert.AreEqual("sendrecv", video.GetDirection(answer));
            Assert.IsNotNull(video.GetAttribute("msid"));
            StringAssert.StartsWith(video.GetAttributes("ssrc").First(), answeringVideo.LocalSsrc + " cname:");
            CollectionAssert.AreEqual(new[] { "nack", "nack pli", "ccm fir", "goog-remb", "transport-cc" }, video.GetFormats().First().Feedback);
            Assert.AreEqual("rtx", video.GetFormats().Last().Name, "of the offer's RTX, taken");
            Assert.AreEqual("1 " + RtpDemux.MidExtensionUri, video.GetAttribute("extmap"), "of the offerer, that receives, the MID extension offered and taken");

            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(offerer.SendRtp(offeredVideo, new byte[200], (uint)(3000 * i), true, 96));
                Assert.IsTrue(answerer.SendRtp(answeringVideo, new byte[200], (uint)(3000 * i), true, 96));
            }
            Assert.IsTrue(offerer.SendRtp(offeredAudio, new byte[100], 960, false, 111));
            Assert.IsTrue(answerer.SendRtp(answeringAudio, new byte[100], 960, false, 111));
            Assert.IsFalse(answerer.SendRtp(answeringVideo, new byte[10], 0, false, 100), "of its own payload type, not negotiated");

            await Until(() => atOfferer.Count >= 6 && atAnswerer.Count >= 6, "the RTP of both\r\n" + string.Join("\r\n", trace));
            Assert.AreEqual(5, atAnswerer.Count(p => p.Track == answeringVideo && p.Ssrc == offeredVideo.LocalSsrc && p.PayloadType == 96));
            Assert.AreEqual(1, atAnswerer.Count(p => p.Track == answeringAudio && p.Ssrc == offeredAudio.LocalSsrc));
            Assert.AreEqual(5, atOfferer.Count(p => p.Track == offeredVideo && p.Ssrc == answeringVideo.LocalSsrc && p.PayloadType == 96));
            Assert.AreEqual(1, atOfferer.Count(p => p.Track == offeredAudio && p.Ssrc == answeringAudio.LocalSsrc));
            Assert.AreEqual((6, 6), (atOfferer.Count, atAnswerer.Count), "none of another track");

            // each side that sent media sends its sender reports to the other
            await Until(() => reportsAtOfferer.Contains(answeringVideo.LocalSsrc) && reportsAtAnswerer.Contains(offeredVideo.LocalSsrc), "the sender reports of both");
        }

        [TestMethod]
        public async Task ReceivesAloneOfNoTrackAdded()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", MediaDirection.SendRecv, H264(96));

            await Connect(offerer, answerer, trace);

            var received = answerer.Tracks.Single();
            Assert.AreEqual(MediaDirection.RecvOnly, received.CurrentDirection);
            Assert.AreEqual("recvonly", answerer.LocalDescription.Media[0].GetDirection(answerer.LocalDescription));
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection, "of a sendrecv offer answered recvonly, what is left is to send");
            Assert.IsTrue(video.IsSending);
            Assert.IsFalse(video.IsReceiving);
            Assert.IsFalse(answerer.SendRtp(received, new byte[10], 0, false, 96));
            Assert.IsTrue(offerer.SendRtp(video, new byte[10], 0, false, 96));
        }

        [TestMethod]
        public async Task SendsToAnOffererThatReceives()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var wanted = offerer.AddTrack("video", MediaDirection.RecvOnly, H264(96));
            var sent = answerer.AddTrack("video", H264(96));
            var received = new ConcurrentQueue<(MediaTrack Track, uint Ssrc)>();
            offerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Track, e.Ssrc));
            var keyFrames = new ConcurrentQueue<MediaTrack>();
            answerer.KeyFrameRequested += (s, track) => keyFrames.Enqueue(track);

            await Connect(offerer, answerer, trace);

            Assert.AreEqual("recvonly", offerer.LocalDescription.Media[0].GetDirection(offerer.LocalDescription));
            Assert.IsFalse(offerer.LocalDescription.Media[0].HasAttribute("msid"), "of one that sends nothing, no stream");
            Assert.AreEqual("sendonly", answerer.LocalDescription.Media[0].GetDirection(answerer.LocalDescription));
            Assert.AreEqual(MediaDirection.RecvOnly, wanted.CurrentDirection);
            Assert.AreEqual(MediaDirection.SendOnly, sent.CurrentDirection);
            Assert.IsFalse(offerer.SendRtp(wanted, new byte[10], 0, false, 96), "of one that receives alone");

            for (int i = 0; i < 3; i++)
                Assert.IsTrue(answerer.SendRtp(sent, new byte[100], (uint)(3000 * i), true, 96));
            await Until(() => received.Count >= 3, "the RTP of the answerer\r\n" + string.Join("\r\n", trace));
            Assert.IsTrue(received.All(p => p.Track == wanted && p.Ssrc == sent.LocalSsrc));

            // a key frame requested by the offerer is reported at the answerer
            Assert.IsTrue(offerer.RequestKeyFrame(wanted));
            await Until(() => keyFrames.Contains(sent), "the Picture Loss Indication at the answerer");
        }

        [TestMethod]
        public async Task TakesAMediaDescriptionOfATrackOfItsFormatsAlone()
        {
            // the offer's video is only H.264 with packetization mode 1; its audio is Opus and PCMU (TestSdp.Offer)
            using var connection = new PeerConnection();
            var vp8 = connection.AddTrack("video", MediaDirection.SendRecv, new RtpFormat { PayloadType = 98, Name = "VP8", ClockRate = 90000 });
            var modeZero = connection.AddTrack("video", MediaDirection.SendRecv, new RtpFormat { PayloadType = 99, Name = "H264", ClockRate = 90000, Parameters = "profile-level-id=42e01f" });
            var pcmu = connection.AddTrack("audio", MediaDirection.SendRecv, new RtpFormat { PayloadType = 0, Name = "PCMU", ClockRate = 8000 });

            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(TestSdp.Offer));

            // the video matches neither of its tracks, so a track is created for it, which receives
            Assert.AreEqual("recvonly", answer.Media[0].GetDirection(answer));
            var made = connection.Tracks.Single(t => t.Mid == "0");
            Assert.IsTrue(made != vp8 && made != modeZero);
            Assert.IsNull(vp8.CurrentDirection);
            Assert.IsNull(modeZero.CurrentDirection);
            Assert.IsNull(vp8.Mid, "of no media description: to be offered later");

            // the audio takes only its PCMU; since the offer is sendonly, the sendrecv track only receives
            Assert.AreEqual("1", pcmu.Mid);
            Assert.AreEqual("0 PCMU/8000", pcmu.Formats.Single().ToString());
            CollectionAssert.AreEqual(new[] { "0" }, answer.Media[1].FormatIds);
            Assert.AreEqual(MediaDirection.RecvOnly, pcmu.CurrentDirection);
            Assert.IsFalse(answer.Media[1].HasAttribute("msid"), "of one that sends nothing");

            CollectionAssert.AreEqual(new[] { made, pcmu, vp8, modeZero }, connection.Tracks.ToArray(), "of the offer's order, the rest after");
        }

        [TestMethod]
        public async Task LeavesATrackThatWouldBeInactiveToAnother()
        {
            // a sendonly track and a sendonly offer leave no direction, so a new track is created for the offer instead
            using var connection = new PeerConnection();
            var sending = connection.AddTrack("video", MediaDirection.SendOnly, H264(96));

            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(TestSdp.Offer));

            Assert.AreEqual("recvonly", answer.Media[0].GetDirection(answer));
            Assert.IsNull(sending.CurrentDirection);
            Assert.AreEqual(3, connection.Tracks.Count, "the video and audio made of the offer, and the one added");
        }
    }
}
