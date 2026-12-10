using SharpICE;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// How the answer and its ICE agent handle the offer's ICE: a lite offerer, a lite answerer, end-of-candidates, a restart in
    /// a new offer, and ICE over TCP only.
    /// </summary>
    [TestClass]
    public class TestIceOfPeerConnection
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

        private static PeerConnection CreateAnswerer(ConcurrentQueue<string> trace, IceAgentOptions ice = null) => new PeerConnection(new PeerConnectionOptions
        {
            Ice = ice ?? TestOfferer.LoopbackIce(IceRole.Controlled),
            Trace = trace.Enqueue,
        });

        private static async Task Connect(TestOfferer offerer, PeerConnection answerer, ConcurrentQueue<string> trace)
        {
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offerer.CreateOffer()));
            await Until(() => answerer.State == PeerConnectionState.Connected && offerer.IsConnected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        // a video packet the offerer sends, and the answerer receives
        private static async Task ReceivesVideo(TestOfferer offerer, PeerConnection answerer, string what)
        {
            var received = new ConcurrentQueue<int>();
            EventHandler<RtpPacketEventArgs> handler = (s, e) => received.Enqueue(e.PayloadType);
            answerer.RtpPacketReceived += handler;
            try
            {
                DateTime deadline = DateTime.UtcNow + Timeout;
                while (received.IsEmpty)
                {
                    if (DateTime.UtcNow > deadline)
                        Assert.Fail($"Timed out waiting for the video {what}.");
                    offerer.SendRtp(TestOfferer.VideoPayloadType, new byte[100], 0, true);
                    await Task.Delay(50);
                }
            }
            finally
            {
                answerer.RtpPacketReceived -= handler;
            }
        }

        [TestMethod]
        public async Task ControlsALiteOfferer()
        {
            var trace = new ConcurrentQueue<string>();
            var ice = TestOfferer.LoopbackIce(IceRole.Controlling);
            ice.Lite = true;
            using var offerer = new TestOfferer(ice);
            using var answerer = CreateAnswerer(trace);

            await Connect(offerer, answerer, trace);

            Assert.AreEqual(IceRole.Controlling, answerer.IceAgent.Role);
            Assert.IsTrue(answerer.IceAgent.RemoteIsLite);
            await ReceivesVideo(offerer, answerer, "of a lite offerer");
        }

        [TestMethod]
        public async Task AnswersAsLite()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            var ice = TestOfferer.LoopbackIce(IceRole.Controlled);
            ice.Lite = true;
            using var answerer = CreateAnswerer(trace, ice);

            string answer = await answerer.CreateAnswerAsync(offerer.CreateOffer());
            Assert.IsTrue(SessionDescription.Parse(answer).HasAttribute("ice-lite"));
            offerer.SetAnswer(answer);
            await Until(() => answerer.State == PeerConnectionState.Connected && offerer.IsConnected, "both to connect\r\n" + string.Join("\r\n", trace));

            Assert.IsTrue(offerer.Ice.RemoteIsLite);
            Assert.AreEqual(IceRole.Controlled, answerer.IceAgent.Role);
            await ReceivesVideo(offerer, answerer, "of a lite answerer");
        }

        [TestMethod]
        public async Task RefusesALiteOfferAsLite()
        {
            var ice = TestOfferer.LoopbackIce(IceRole.Controlling);
            ice.Lite = true;
            using var offerer = new TestOfferer(ice);
            var answererIce = TestOfferer.LoopbackIce(IceRole.Controlled);
            answererIce.Lite = true;
            using var answerer = CreateAnswerer(new ConcurrentQueue<string>(), answererIce);

            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => answerer.CreateAnswerAsync(offerer.CreateOffer()));
        }

        [TestMethod]
        public async Task TakesTheEndOfTheOfferersCandidates()
        {
            using var offerer = new TestOfferer { EndOfCandidates = true };
            using var answerer = CreateAnswerer(new ConcurrentQueue<string>());
            await answerer.CreateAnswerAsync(offerer.CreateOffer());
            Assert.IsTrue(answerer.IceAgent.RemoteGatheringComplete);

            // trickled: an empty candidate, which a browser sends last, before the offer is answered
            using var trickling = new TestOfferer();
            using var other = CreateAnswerer(new ConcurrentQueue<string>());
            Assert.IsTrue(other.AddRemoteCandidate(""));
            await other.CreateAnswerAsync(trickling.CreateOffer());
            Assert.IsTrue(other.IceAgent.RemoteGatheringComplete);
        }

        [TestMethod]
        public async Task RestartsIceOfANewOffer()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            await Connect(offerer, answerer, trace);
            await ReceivesVideo(offerer, answerer, "before the restart");
            var first = SessionDescription.Parse(answerer.LocalDescription.ToString());
            string ufrag = answerer.IceAgent.LocalUfrag;
            var selected = answerer.IceAgent.SelectedPair;

            offerer.RestartIce();
            await ReceivesVideo(offerer, answerer, "while the new offer is on its way");
            string answer = await answerer.CreateAnswerAsync(offerer.CreateOffer());

            var second = SessionDescription.Parse(answer);
            var media = second.Media.First(m => m.Port != 0);
            Assert.AreNotEqual(ufrag, second.GetAttribute(media, "ice-ufrag"), "the answer of the agent's new credentials");
            Assert.AreEqual(answerer.IceAgent.LocalUfrag, second.GetAttribute(media, "ice-ufrag"));
            string[] firstOrigin = first.Lines.First(l => l.Type == 'o').Value.Split(' ');
            string[] secondOrigin = second.Lines.First(l => l.Type == 'o').Value.Split(' ');
            Assert.AreEqual(firstOrigin[1], secondOrigin[1], "one session");
            Assert.AreEqual(int.Parse(firstOrigin[2]) + 1, int.Parse(secondOrigin[2]), "of the next version");
            Assert.IsTrue(trace.Any(line => line.Contains("ICE restart of the offer")));

            offerer.SetAnswer(answer);
            await Until(() => answerer.IceAgent.SelectedPair != selected && answerer.IceAgent.SelectedPair?.Nominated == true,
                "a pair of the new credentials\r\n" + string.Join("\r\n", trace));
            Assert.AreEqual(PeerConnectionState.Connected, answerer.State, "the DTLS association as it was");
            await ReceivesVideo(offerer, answerer, "after the restart");

            // an unchanged offer: no restart, and the answer keeps the same credentials
            string again = await answerer.CreateAnswerAsync(offerer.CreateOffer());
            Assert.AreEqual(answerer.IceAgent.LocalUfrag, SessionDescription.Parse(again).GetAttribute(media, "ice-ufrag"));
            Assert.AreEqual(1, trace.Count(line => line.Contains("ICE restart of the offer")));
        }

        [TestMethod]
        public async Task RefusesANewOfferOfAnotherFingerprint()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new TestOfferer();
            using var answerer = CreateAnswerer(trace);
            await Connect(offerer, answerer, trace);

            offerer.Fingerprint = string.Join(":", Enumerable.Repeat("AB", 32));
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => answerer.CreateAnswerAsync(offerer.CreateOffer()));
        }

        [TestMethod]
        public async Task ConnectsOverTcpAlone()
        {
            var trace = new ConcurrentQueue<string>();
            var ice = TestOfferer.LoopbackIce(IceRole.Controlling);
            ice.IncludeUdp = false;
            ice.IncludeTcp = true;
            using var offerer = new TestOfferer(ice);
            var answererIce = TestOfferer.LoopbackIce(IceRole.Controlled);
            answererIce.IncludeUdp = false;
            answererIce.IncludeTcp = true;
            using var answerer = CreateAnswerer(trace, answererIce);

            await Connect(offerer, answerer, trace);

            Assert.IsTrue(answerer.IceAgent.SelectedPair.IsTcp);
            Assert.IsTrue(answerer.LocalDescription.ToString().Contains("tcptype passive"));
            await ReceivesVideo(offerer, answerer, "over TCP");
        }
    }
}
