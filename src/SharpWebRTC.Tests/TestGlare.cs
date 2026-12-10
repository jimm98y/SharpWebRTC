using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// Rolling back an unanswered offer: on glare (both sides offering at once) the polite side rolls back and answers the
    /// other's offer, then offers what it rolled back; after a first offer is rolled back, the peer's offer is answered with a
    /// new agent; and perfect negotiation, driven by NegotiationNeeded, between two peers that add tracks at once.
    /// </summary>
    [TestClass]
    public class TestGlare
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        private static Task Until(Func<bool> condition, string what) => Until(condition, () => what);

        // the description of what is awaited is built only when it times out, so it includes the trace up to then
        private static async Task Until(Func<bool> condition, Func<string> what)
        {
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"Timed out waiting for {what()}.");
                await Task.Delay(20);
            }
        }

        private static PeerConnection Create(SharpICE.IceRole role, ConcurrentQueue<string> trace, string name) => new PeerConnection(new PeerConnectionOptions
        {
            Ice = TestOfferer.LoopbackIce(role),
            Trace = message => trace.Enqueue(name + ": " + message),
        });

        private static async Task Negotiate(PeerConnection offerer, PeerConnection answerer)
            => offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));

        private static async Task Connect(PeerConnection offerer, PeerConnection answerer, ConcurrentQueue<string> trace)
        {
            await Negotiate(offerer, answerer);
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        private static RtpFormat H264() => new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000, Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f" };

        private static RtpFormat Opus() => new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 };

        [TestMethod]
        public async Task ThePoliteSideRollsBackAndAnswers()
        {
            var trace = new ConcurrentQueue<string>();
            using var impolite = Create(SharpICE.IceRole.Controlling, trace, "impolite");
            using var polite = Create(SharpICE.IceRole.Controlled, trace, "polite");
            impolite.AddTrack("audio", MediaDirection.SendRecv, Opus());
            await Connect(impolite, polite, trace);
            var before = polite.LocalDescription;
            int needed = 0;
            polite.NegotiationNeeded += (s, e) => Interlocked.Increment(ref needed);

            // both add a track, and both offer at once
            var video = impolite.AddTrack("video", MediaDirection.SendRecv, H264());
            var audio = polite.AddTrack("audio", MediaDirection.SendOnly, Opus());
            string impoliteOffer = await impolite.CreateOfferAsync();
            string politeOffer = await polite.CreateOfferAsync();
            Assert.AreEqual("1", audio.Mid, "of the polite side's offer");

            // the impolite side ignores the polite one's offer: with its own offer under way, it doesn't answer
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => impolite.CreateAnswerAsync(politeOffer));
            // the polite side rolls back, and answers
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => polite.CreateAnswerAsync(impoliteOffer), "of glare, nothing answered before the rollback");
            polite.Rollback();
            Assert.AreEqual(SignalingState.Stable, polite.SignalingState);
            Assert.AreSame(before, polite.LocalDescription, "the description before its offer");
            Assert.IsNull(audio.Mid, "of no media description again");
            impolite.SetAnswer(await polite.CreateAnswerAsync(impoliteOffer));

            // the impolite side's video is accepted; the polite side's audio is left out, and offered on its NegotiationNeeded
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection, "of the polite side's answer, of no video of its own: receiving it");
            Assert.IsNull(audio.CurrentDirection);
            await Until(() => Volatile.Read(ref needed) >= 1, "the polite side's NegotiationNeeded, of what it rolled back");
            await Negotiate(polite, impolite);
            Assert.AreEqual(("2", MediaDirection.SendOnly), (audio.Mid, audio.CurrentDirection));
            Assert.AreEqual(SignalingState.Stable, impolite.SignalingState);
            Assert.AreEqual(SignalingState.Stable, polite.SignalingState);
            Assert.AreEqual(PeerConnectionState.Connected, polite.State);
        }

        [TestMethod]
        public async Task AnswersOfANewAgentOnceItsFirstOfferIsRolledBack()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var polite = Create(SharpICE.IceRole.Controlling, trace, "polite");
            offerer.AddTrack("video", H264());
            var own = polite.AddTrack("video", MediaDirection.SendRecv, H264());

            await polite.CreateOfferAsync();
            var first = polite.IceAgent;
            Assert.IsNotNull(first);
            polite.Rollback();
            Assert.IsNull(polite.LocalDescription);
            Assert.IsNull(polite.IceAgent, "its agent, of the offerer's role, closed");
            Assert.IsNull(own.Mid);

            // answered with a new, controlled agent; its track takes the offer's video
            await Connect(offerer, polite, trace);
            Assert.AreNotSame(first, polite.IceAgent);
            Assert.AreEqual(SharpICE.IceRole.Controlled, polite.IceAgent.Role);
            Assert.AreEqual(MediaDirection.RecvOnly, own.CurrentDirection, "of a sendonly offer, receiving");
        }

        [TestMethod]
        public async Task RollsBackNothingWhenStable()
        {
            using var connection = new PeerConnection();
            Assert.ThrowsExactly<InvalidOperationException>(() => connection.Rollback());
            connection.AddTrack("video", H264());
            await connection.CreateOfferAsync();
            connection.Rollback();
            Assert.ThrowsExactly<InvalidOperationException>(() => connection.Rollback(), "once rolled back, nothing more");
            // offered again, as before
            var offer = SessionDescription.Parse(await connection.CreateOfferAsync());
            Assert.AreEqual("0", offer.Media.Single().Mid);
        }

        // the pattern of RFC 8829 4.1.10.2 and WebRTC's "perfect negotiation": each side offers on its NegotiationNeeded; when
        // the peer's offer arrives while its own is under way, the impolite side ignores it and the polite one rolls back. The
        // signaling channel keeps the order of what each side sends, as the pattern requires: the polite side's answer arrives
        // before the offer it makes afterwards, otherwise the impolite side, its own offer still unanswered, would ignore it
        private sealed class Signaling
        {
            private readonly PeerConnection _self;
            private readonly bool _polite;
            private readonly ConcurrentQueue<string> _trace;
            private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
            // messages from the peer, handled one at a time in the order they were sent
            private readonly object _inboxLock = new object();
            private Task _inbox = Task.CompletedTask;

            public Signaling(PeerConnection self, bool polite, ConcurrentQueue<string> trace)
            {
                _self = self;
                _polite = polite;
                _trace = trace;
                self.NegotiationNeeded += async (s, e) => await Logged("negotiation needed", OnNegotiationNeeded);
            }

            public Signaling Peer { get; set; }

            public int Ignored;

            private string Name => _polite ? "polite" : "impolite";

            // traces each step, and why a step failed: nothing else would observe a handler's exception
            private async Task Logged(string what, Func<Task> step)
            {
                try
                {
                    _trace.Enqueue($"{Name}: signaling {what}, {_self.SignalingState}");
                    await step();
                }
                catch (Exception ex)
                {
                    _trace.Enqueue($"{Name}: signaling {what} failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // a message to the peer, after those sent before it
            private void Send(string what, Func<Task> step)
            {
                var peer = Peer;
                lock (peer._inboxLock)
                    peer._inbox = peer._inbox.ContinueWith(_ => peer.Logged(what, step), TaskScheduler.Default).Unwrap();
            }

            private async Task OnNegotiationNeeded()
            {
                await _lock.WaitAsync();
                try
                {
                    if (_self.SignalingState != SignalingState.Stable)
                        return;
                    string offer = await _self.CreateOfferAsync();
                    Send("offer", () => Peer.OnOffer(offer));
                }
                finally
                {
                    _lock.Release();
                }
            }

            private async Task OnOffer(string offer)
            {
                await _lock.WaitAsync();
                try
                {
                    if (_self.SignalingState == SignalingState.HaveLocalOffer)
                    {
                        if (!_polite)
                        {
                            _trace.Enqueue($"{Name}: ignores the peer's offer, of its own");
                            Interlocked.Increment(ref Ignored);
                            return;
                        }
                        _self.Rollback();
                    }
                    string answer = await _self.CreateAnswerAsync(offer);
                    // sent before the lock is released, so before any offer it makes afterwards
                    Send("answer", () => Peer.OnAnswer(answer));
                }
                finally
                {
                    _lock.Release();
                }
            }

            private async Task OnAnswer(string answer)
            {
                await _lock.WaitAsync();
                try
                {
                    // if its own offer was rolled back, an answer to it applies to nothing
                    if (_self.SignalingState == SignalingState.HaveLocalOffer)
                        _self.SetAnswer(answer);
                }
                finally
                {
                    _lock.Release();
                }
            }
        }

        [TestMethod]
        public async Task NegotiatesPerfectlyOfTracksAddedAtOnce()
        {
            var trace = new ConcurrentQueue<string>();
            using var impolite = Create(SharpICE.IceRole.Controlling, trace, "impolite");
            using var polite = Create(SharpICE.IceRole.Controlled, trace, "polite");
            impolite.AddTrack("audio", MediaDirection.SendRecv, Opus());
            await Connect(impolite, polite, trace);

            var a = new Signaling(impolite, polite: false, trace);
            var b = new Signaling(polite, polite: true, trace);
            a.Peer = b;
            b.Peer = a;

            // on both sides at once: each raises NegotiationNeeded and makes an offer, and the two offers collide
            var video = impolite.AddTrack("video", MediaDirection.SendRecv, H264());
            var other = polite.AddTrack("video", MediaDirection.SendOnly, new RtpFormat { PayloadType = 98, Name = "VP8", ClockRate = 90000 });

            await Until(() => video.CurrentDirection != null && other.CurrentDirection != null
                && impolite.SignalingState == SignalingState.Stable && polite.SignalingState == SignalingState.Stable,
                () => $"both tracks negotiated, both stable: {impolite.SignalingState}, {polite.SignalingState}, {video.CurrentDirection}, {other.CurrentDirection}\r\n"
                    + string.Join("\r\n", trace.Where(line => !line.Contains("ICE:"))));
            Assert.AreNotEqual(video.Mid, other.Mid, "of a media description each");
            Assert.IsTrue(video.IsSending);
            Assert.IsTrue(other.IsSending);
            Assert.AreEqual(PeerConnectionState.Connected, polite.State);
        }
    }
}
