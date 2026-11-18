using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>Simulcast received (RFC 8853): the layers of the offer's RIDs answered, each of its source, and their retransmissions of the repaired RID.</summary>
    [TestClass]
    public class TestSimulcast
    {
        private const string Rid = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
        private const string RepairedRid = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";

        [TestMethod]
        public async Task ReceivesTheLayersOfTheirRids()
        {
            using var offerer = new TestOfferer { MidExtensionId = 1 };
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            // of no "a=ssrc", as browsers offer simulcast: the layers of their RIDs, and RTX of the repaired RID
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

            // a retransmission of the layer f's first packet, of its own source, of the repaired RID alone
            offerer.SendRtp(0xC, 97, new byte[] { 0, 0, 2, 9 }, 0, true, (1, "0"), (11, "f"));
            await TestPeers.Until(() => received.Count == 7, "the retransmission");
            var repaired = received.Last();
            Assert.AreEqual(((uint)0xB, (ushort)0, "f", (byte)2), (repaired.Ssrc, repaired.Sequence, repaired.Rid, repaired.First));
        }
    }
}
