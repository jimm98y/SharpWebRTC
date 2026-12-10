using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>Receiving simulcast (RFC 8853): the layers of the offer's RIDs answered, each on its own SSRC, and their retransmissions identified by the repaired RID.</summary>
    [TestClass]
    public class TestSimulcast
    {
        [TestMethod]
        public async Task SendsTheLayersOfItsRids()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling), ReportInterval = TimeSpan.FromMilliseconds(200) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", MediaDirection.SendOnly, new[] { "q", "h", "f" }, new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            string offer = await offerer.CreateOfferAsync();
            StringAssert.Contains(offer, "a=rid:q send\r\na=rid:h send\r\na=rid:f send\r\na=simulcast:send q;h;f\r\n");
            Assert.IsFalse(offer.Contains("a=ssrc:"), "of its RIDs alone");
            string answer = await answerer.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "a=simulcast:recv q;h;f\r\n");
            offerer.SetAnswer(answer);
            Assert.IsTrue(video.IsLayerSending("q") && video.IsLayerSending("h") && video.IsLayerSending("f"));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentQueue<(uint Ssrc, string Rid, byte First)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Ssrc, e.Rid, e.Buffer[e.PayloadOffset]));
            // layer h loses its 3rd packet, which is resent over RTX with the repaired RID
            int ofH = 0;
            offerer.DropOutgoing = sequence => false;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(offerer.SendRtp(video, "q", new byte[] { 1, (byte)i }, (uint)(i * 3000), true, 96));
                offerer.DropOutgoing = sequence => ++ofH == 3;
                Assert.IsTrue(offerer.SendRtp(video, "h", new byte[] { 2, (byte)i }, (uint)(i * 3000), true, 96));
                offerer.DropOutgoing = null;
                Assert.IsTrue(offerer.SendRtp(video, "f", new byte[] { 3, (byte)i }, (uint)(i * 3000), true, 96));
            }
            Assert.IsFalse(offerer.SendRtp(video, "x", new byte[1], 0, true, 96), "of no such layer");
            await TestPeers.Until(() => received.Count == 15, "the packets of the three layers, and the one lost");
            foreach (var (rid, first) in new[] { ("q", (byte)1), ("h", (byte)2), ("f", (byte)3) })
            {
                var layer = received.Where(r => r.Rid == rid).ToList();
                Assert.AreEqual(5, layer.Count, rid);
                Assert.IsTrue(layer.All(r => r.First == first && r.Ssrc == layer[0].Ssrc), rid);
            }
            Assert.AreEqual(3, received.Select(r => r.Ssrc).Distinct().Count(), "a source of each");
            Assert.AreEqual(1, offerer._rtxSent);
            var outbound = offerer.GetStats().Outbound;
            CollectionAssert.AreEqual(new[] { "q", "h", "f" }, outbound.Select(o => o.Rid).ToArray());
            Assert.IsTrue(outbound.All(o => o.PacketsSent == 5));
        }

        [TestMethod]
        public async Task SendsTheFirstLayerAloneOfAPeerOfNoSimulcast()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", MediaDirection.SendOnly, new[] { "q", "f" }, new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            // as a browser that doesn't support simulcast answers
            string answer = await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync());
            answer = string.Join("\r\n", answer.Split(new[] { "\r\n" }, StringSplitOptions.None).Where(l => !l.StartsWith("a=rid:") && !l.StartsWith("a=simulcast:")));
            offerer.SetAnswer(answer);
            Assert.IsTrue(video.IsLayerSending("q"));
            Assert.IsFalse(video.IsLayerSending("f"));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");
            var received = new ConcurrentQueue<uint>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue(e.Ssrc);
            Assert.IsTrue(offerer.SendRtp(video, "q", new byte[3], 0, true, 96));
            Assert.IsFalse(offerer.SendRtp(video, "f", new byte[3], 0, true, 96));
            Assert.IsTrue(offerer.SendRtp(video, new byte[3], 3000, true, 96), "of no RID, the first");
            await TestPeers.Until(() => received.Count == 2, "the first layer's");
            Assert.IsTrue(received.All(s => s == video.LocalSsrc));
        }

        private const string Rid = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
        private const string RepairedRid = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";

        [TestMethod]
        public async Task ReceivesTheLayersOfTheirRids()
        {
            using var offerer = new TestOfferer { MidExtensionId = 1 };
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            // with no "a=ssrc", as browsers offer simulcast: the layers identified by their RIDs, and RTX by the repaired RID
            string offer = offerer.CreateOffer();
            int video = offer.IndexOf("m=video");
            int audio = offer.IndexOf("m=audio");
            string media = offer.Substring(video, audio - video)
                .Replace("UDP/TLS/RTP/SAVPF 96\r\n", "UDP/TLS/RTP/SAVPF 96 97\r\n")
                .Replace("a=rtcp-mux\r\n", "a=rtcp-mux\r\na=extmap:10 " + Rid + "\r\na=extmap:11 " + RepairedRid + "\r\n")
                + "a=rtpmap:97 rtx/90000\r\na=fmtp:97 apt=96\r\na=rid:q send\r\na=rid:f send\r\na=simulcast:send q;~f\r\n";
            offer = offer.Substring(0, video) + media + offer.Substring(audio);

            string answer = await answerer.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "a=rid:q recv\r\na=rid:f recv\r\na=simulcast:recv q;f\r\n");
            StringAssert.Contains(answer, "a=extmap:10 " + Rid + "\r\n");
            var track = answerer.Tracks.First(t => t.Kind == "video");
            CollectionAssert.AreEqual(new[] { "q", "f" }, track.Rids.ToArray());
            offerer.SetAnswer(answer);
            await TestPeers.Until(() => offerer.IsConnected, "DTLS");

            var received = new ConcurrentQueue<(uint Ssrc, ushort Sequence, string Rid, byte First)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Ssrc, e.SequenceNumber, e.Rid, e.Buffer[e.PayloadOffset]));
            for (int i = 0; i < 3; i++)
            {
                offerer.SendRtp(0xA, 96, new byte[] { 1, (byte)i }, (uint)(i * 3000), true, (1, "0"), (10, "q"));
                offerer.SendRtp(0xB, 96, new byte[] { 2, (byte)i }, (uint)(i * 3000), true, (1, "0"), (10, "f"));
            }
            await TestPeers.Until(() => received.Count == 6, "the packets of both layers");
            Assert.IsTrue(received.Where(r => r.Ssrc == 0xA).All(r => r.Rid == "q" && r.First == 1));
            Assert.IsTrue(received.Where(r => r.Ssrc == 0xB).All(r => r.Rid == "f" && r.First == 2));

            // a retransmission of layer f's first packet, on its own SSRC, identified only by the repaired RID
            offerer.SendRtp(0xC, 97, new byte[] { 0, 0, 2, 9 }, 0, true, (1, "0"), (11, "f"));
            await TestPeers.Until(() => received.Count == 7, "the retransmission");
            var repaired = received.Last();
            Assert.AreEqual(((uint)0xB, (ushort)0, "f", (byte)2), (repaired.Ssrc, repaired.Sequence, repaired.Rid, repaired.First));
        }
    }
}
