using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// Offers and answers after the first, of either side, on the connection as it is: a track added, stopped, of its
    /// direction changed; the media descriptions kept in their places; ICE and DTLS as they were; NegotiationNeeded and
    /// TrackAdded; and a later offer refused, of nothing of the connection changed.
    /// </summary>
    [TestClass]
    public class TestRenegotiation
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
            await Negotiate(offerer, answerer);
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        // an offer of the one, answered by the other
        private static async Task Negotiate(PeerConnection offerer, PeerConnection answerer)
            => offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));

        private static RtpFormat H264() => new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000, Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f" };

        private static RtpFormat Opus() => new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 };

        // of an event raised, its count, as it is raised
        private static Func<int> Count(Action<Action> subscribe)
        {
            int count = 0;
            subscribe(() => System.Threading.Interlocked.Increment(ref count));
            return () => System.Threading.Volatile.Read(ref count);
        }

        // the packets of a track, as they come
        private static ConcurrentQueue<MediaTrack> Received(PeerConnection connection)
        {
            var received = new ConcurrentQueue<MediaTrack>();
            connection.RtpPacketReceived += (s, e) => received.Enqueue(e.Track);
            return received;
        }

        [TestMethod]
        public async Task TakesAProvisionalAnswerAndThenTheFinalOne()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var audio = offerer.AddTrack("audio", MediaDirection.SendOnly, Opus());
            var atAnswerer = Received(answerer);
            string answer = await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync());
            // of the pranswer, media begun, the offer still under way
            offerer.SetAnswer(answer, provisional: true);
            Assert.AreEqual(SignalingState.HaveRemotePrAnswer, offerer.SignalingState);
            await Until(() => offerer.State == PeerConnectionState.Connected, "the offerer to connect of the pranswer");
            Assert.IsTrue(offerer.SendRtp(audio, new byte[10], 0, false, 111));
            await Until(() => atAnswerer.Count > 0, "early media");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => offerer.CreateOfferAsync(), "of an offer under way");
            offerer.SetAnswer(answer);
            Assert.AreEqual(SignalingState.Stable, offerer.SignalingState);
            Assert.ThrowsExactly<InvalidOperationException>(() => offerer.SetAnswer(answer), "of no offer under way");
            Assert.IsTrue(offerer.SendRtp(audio, new byte[10], 960, false, 111));
            await Until(() => atAnswerer.Count > 1, "media after the final answer");
        }

        [TestMethod]
        public async Task AddsAVideoOfTheOfferer()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var audio = offerer.AddTrack("audio", MediaDirection.SendRecv, Opus());
            var needed = Count(raise => offerer.NegotiationNeeded += (s, e) => raise());
            var added = new ConcurrentQueue<MediaTrack>();
            answerer.TrackAdded += (s, track) => added.Enqueue(track);
            var atAnswerer = Received(answerer);

            await Connect(offerer, answerer, trace);
            Assert.AreEqual(0, needed(), "of the tracks of the first offer, none needed");
            Assert.AreEqual(1, added.Count, "the audio, of the first offer");
            string ufrag = offerer.IceAgent.LocalUfrag;
            var pair = answerer.IceAgent.SelectedPair;

            var video = offerer.AddTrack("video", MediaDirection.SendRecv, H264());
            await Until(() => needed() == 1, "NegotiationNeeded of the track added");
            await Negotiate(offerer, answerer);

            // the audio in its place, the video after it, of a mid of its own; the answerer's of it, made to receive
            var offer = SessionDescription.Parse(offerer.LocalDescription.ToString());
            CollectionAssert.AreEqual(new[] { "audio", "video" }, offer.Media.Select(m => m.Kind).ToArray());
            CollectionAssert.AreEqual(new[] { "0", "1" }, offer.BundleGroup.ToArray());
            Assert.AreEqual("1", video.Mid);
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection);
            Assert.AreEqual(2, added.Count);
            var made = added.Last();
            Assert.AreEqual(("video", "1", MediaDirection.RecvOnly), (made.Kind, made.Mid, made.CurrentDirection));
            CollectionAssert.AreEqual(new[] { "0", "1" }, answerer.Tracks.Select(t => t.Mid).ToArray());
            Assert.AreEqual(SignalingState.Stable, offerer.SignalingState);
            Assert.AreEqual(SignalingState.Stable, answerer.SignalingState);

            // ICE and DTLS as they were
            Assert.AreEqual(ufrag, offerer.IceAgent.LocalUfrag);
            Assert.AreSame(pair, answerer.IceAgent.SelectedPair);
            Assert.AreEqual(PeerConnectionState.Connected, answerer.State);

            for (int i = 0; i < 3; i++)
            {
                Assert.IsTrue(offerer.SendRtp(video, new byte[100], (uint)(3000 * i), true, 96));
                Assert.IsTrue(offerer.SendRtp(audio, new byte[50], (uint)(960 * i), false, 111));
            }
            await Until(() => atAnswerer.Count(t => t == made) >= 3 && atAnswerer.Count(t => t.Kind == "audio") >= 3, "the video and the audio at the answerer\r\n" + string.Join("\r\n", trace));
            Assert.AreEqual(0, needed() - 1, "none more, once offered");
        }

        [TestMethod]
        public async Task AddsAVideoOfTheAnswerer()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            offerer.AddTrack("audio", MediaDirection.SendRecv, Opus());
            var added = new ConcurrentQueue<MediaTrack>();
            offerer.TrackAdded += (s, track) => added.Enqueue(track);
            var atOfferer = Received(offerer);
            await Connect(offerer, answerer, trace);
            string dtlsRole = answerer.LocalDescription.Media[0].GetAttribute("setup");
            Assert.AreEqual(0, added.Count, "of an answerer of no track, nothing sent back");

            // the answerer offers now: of the first offerer, the answer
            var needed = Count(raise => answerer.NegotiationNeeded += (s, e) => raise());
            var video = answerer.AddTrack("video", H264());
            await Until(() => needed() == 1, "NegotiationNeeded of the answerer's track");
            string offer = await answerer.CreateOfferAsync();
            Assert.AreEqual(SignalingState.HaveLocalOffer, answerer.SignalingState);
            var parsed = SessionDescription.Parse(offer);
            Assert.AreEqual("actpass", parsed.Media[1].GetAttribute("setup"));
            Assert.AreEqual("recvonly", parsed.Media[0].GetDirection(parsed), "the audio as the answerer asks it: of a track made of the offer, to receive");

            string answer = await offerer.CreateAnswerAsync(offer);
            var answered = SessionDescription.Parse(answer);
            Assert.AreEqual(dtlsRole == "active" ? "passive" : "active", answered.Media[0].GetAttribute("setup"), "the DTLS roles as they are");
            answerer.SetAnswer(answer);

            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection);
            var made = added.Last();
            Assert.AreEqual(("video", video.Mid, MediaDirection.RecvOnly), (made.Kind, made.Mid, made.CurrentDirection));
            for (int i = 0; i < 3; i++)
                Assert.IsTrue(answerer.SendRtp(video, new byte[100], (uint)(3000 * i), true, 96));
            await Until(() => atOfferer.Count(t => t == made) >= 3, "the answerer's video at the offerer\r\n" + string.Join("\r\n", trace));
        }

        [TestMethod]
        public async Task StopsATrack()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var audio = offerer.AddTrack("audio", Opus());
            await Connect(offerer, answerer, trace);
            var atAnswerer = Received(answerer);
            Assert.IsTrue(offerer.SendRtp(video, new byte[100], 0, true, 96));
            await Until(() => atAnswerer.Any(t => t.Kind == "video"), "the video before it stops");

            var needed = Count(raise => offerer.NegotiationNeeded += (s, e) => raise());
            video.Stop();
            Assert.IsTrue(video.IsStopped);
            Assert.IsFalse(video.IsSending, "of no more, at once");
            Assert.IsFalse(offerer.SendRtp(video, new byte[100], 3000, true, 96));
            await Until(() => needed() == 1, "NegotiationNeeded of the track stopped");

            await Negotiate(offerer, answerer);
            var offer = offerer.LocalDescription;
            Assert.AreEqual(0, offer.Media[0].Port, "its place kept, of a port of 0");
            Assert.AreEqual("0", offer.Media[0].Mid);
            Assert.AreEqual("1", offer.BundleGroup.Single());
            var stopped = answerer.Tracks.Single(t => t.Kind == "video");
            Assert.IsTrue(stopped.IsStopped);
            Assert.AreEqual(MediaDirection.Inactive, stopped.CurrentDirection);
            Assert.AreEqual(0, answerer.LocalDescription.Media[0].Port);

            // the audio as it was; and of an offer after, of the answerer's, the video's place kept still
            Assert.IsTrue(offerer.SendRtp(audio, new byte[50], 0, false, 111));
            await Until(() => atAnswerer.Any(t => t.Kind == "audio"), "the audio after the video stopped");
            await Negotiate(answerer, offerer);
            Assert.AreEqual(0, answerer.LocalDescription.Media[0].Port);
            Assert.AreEqual(2, answerer.LocalDescription.Media.Count);
            Assert.IsTrue(video.IsStopped);
            Assert.IsTrue(audio.IsSending);
        }

        [TestMethod]
        public async Task ChangesTheDirections()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            await Connect(offerer, answerer, trace);
            var received = answerer.Tracks.Single();
            Assert.AreEqual(MediaDirection.RecvOnly, received.CurrentDirection);
            var atOfferer = Received(offerer);

            // the answerer's track made of the offer to send too: of its offer, the offerer's sendonly leaves it receiving
            received.Direction = MediaDirection.SendRecv;
            Assert.AreEqual(MediaDirection.RecvOnly, received.CurrentDirection, "as it was, until negotiated");
            await Negotiate(answerer, offerer);
            Assert.AreEqual("sendonly", offerer.LocalDescription.Media[0].GetDirection(offerer.LocalDescription));
            Assert.AreEqual(MediaDirection.RecvOnly, received.CurrentDirection);
            Assert.IsFalse(answerer.SendRtp(received, new byte[10], 0, false, 96));

            // the offerer's track to receive too: both send
            video.Direction = MediaDirection.SendRecv;
            await Negotiate(offerer, answerer);
            Assert.AreEqual(MediaDirection.SendRecv, video.CurrentDirection);
            Assert.AreEqual(MediaDirection.SendRecv, received.CurrentDirection);
            for (int i = 0; i < 3; i++)
                Assert.IsTrue(answerer.SendRtp(received, new byte[100], (uint)(3000 * i), true, 96));
            await Until(() => atOfferer.Count(t => t == video) >= 3, "the answerer's video at the offerer\r\n" + string.Join("\r\n", trace));

            // and back to sending alone: of the answer, receiving nothing
            video.Direction = MediaDirection.SendOnly;
            await Negotiate(offerer, answerer);
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection);
            Assert.AreEqual(MediaDirection.RecvOnly, received.CurrentDirection);
            Assert.IsFalse(video.IsReceiving);
        }

        [TestMethod]
        public async Task RefusesALaterOfferOfNothingChanged()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            offerer.AddTrack("video", H264());
            offerer.AddTrack("audio", Opus());
            await Connect(offerer, answerer, trace);
            var description = answerer.LocalDescription;
            var directions = answerer.Tracks.Select(t => (t.Mid, t.CurrentDirection)).ToList();

            string offer = await offerer.CreateOfferAsync();
            // its media descriptions of another order
            var reordered = SessionDescription.Parse(offer);
            reordered.Media.Reverse();
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => answerer.CreateAnswerAsync(reordered.ToString()));
            // the DTLS roles turned: the answerer, the client, of an offer that is the active one too
            Assert.AreEqual("active", description.Media[0].GetAttribute("setup"));
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => answerer.CreateAnswerAsync(offer.Replace("a=setup:actpass", "a=setup:active")));
            // another fingerprint
            var other = SessionDescription.Parse(offer);
            string fingerprint = other.Media[0].GetAttribute("fingerprint");
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => answerer.CreateAnswerAsync(offer.Replace(fingerprint, "sha-256 " + string.Join(":", Enumerable.Repeat("AB", 32)))));

            Assert.AreSame(description, answerer.LocalDescription);
            CollectionAssert.AreEqual(directions, answerer.Tracks.Select(t => (t.Mid, t.CurrentDirection)).ToList());
            Assert.AreEqual(SignalingState.Stable, answerer.SignalingState);

            // the offer as it was, answered
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offer));
            Assert.AreEqual(SignalingState.Stable, offerer.SignalingState);
        }

        [TestMethod]
        public async Task OffersOfATrackAddedHandler()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            offerer.AddTrack("video", H264());
            Task<string> reoffer = null;
            // of the negotiation done when it is told of: an offer of its own, at once
            answerer.TrackAdded += (s, track) => reoffer = answerer.CreateOfferAsync();

            await Connect(offerer, answerer, trace);

            Assert.IsNotNull(reoffer);
            StringAssert.StartsWith(await reoffer, "v=0");
            Assert.AreEqual(SignalingState.HaveLocalOffer, answerer.SignalingState);
            answerer.SetAnswer(await offerer.CreateAnswerAsync(await reoffer));
            Assert.AreEqual(SignalingState.Stable, answerer.SignalingState);
        }

        [TestMethod]
        public async Task TellsOfANegotiationNeededOnceStable()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var needed = Count(raise => offerer.NegotiationNeeded += (s, e) => raise());
            var video = offerer.AddTrack("video", H264());
            await Task.Delay(100);
            Assert.AreEqual(0, needed(), "before the first offer, it is of that one");

            await Connect(offerer, answerer, trace);
            string offer = await offerer.CreateOfferAsync();
            // of a change while the offer is under way: once answered
            video.Direction = MediaDirection.SendRecv;
            await Task.Delay(100);
            Assert.AreEqual(0, needed(), "not while the offer is under way");
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offer));
            await Until(() => needed() == 1, "NegotiationNeeded once stable");
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection, "of the offer before the change");
        }
    }
}
