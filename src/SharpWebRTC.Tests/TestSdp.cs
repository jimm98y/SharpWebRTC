using SharpWebRTC.SDP;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>An offer as RTSPtoWebRTC's server makes it - H.264 and Opus, bundled - read, and the answer to it.</summary>
    [TestClass]
    public class TestSdp
    {
        internal const string Offer =
            "v=0\r\n" +
            "o=- 7357273 0 IN IP4 127.0.0.1\r\n" +
            "s=-\r\n" +
            "t=0 0\r\n" +
            "a=group:BUNDLE 0 1 2\r\n" +
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\n" +
            "c=IN IP4 0.0.0.0\r\n" +
            "a=ice-ufrag:ABCD\r\n" +
            "a=ice-pwd:0123456789abcdefghijklmn\r\n" +
            "a=fingerprint:sha-256 C6:9C:7A:B8:79:2B:7A:4A:6C:53:F9:1A:9A:5D:4E:7B:D2:F5:3A:58:E2:91:F3:C0:7B:5A:4F:8D:22:A8:A5:15\r\n" +
            "a=candidate:1 1 udp 2130706431 192.0.2.10 50000 typ host generation 0\r\n" +
            "a=setup:actpass\r\n" +
            "a=mid:0\r\n" +
            "a=sendonly\r\n" +
            "a=rtcp-mux\r\n" +
            "a=rtpmap:96 H264/90000\r\n" +
            "a=rtcp-fb:96 nack pli\r\n" +
            "a=rtcp-fb:96 goog-remb\r\n" +
            "a=fmtp:96 profile-level-id=42e01f;level-asymmetry-allowed=1;packetization-mode=1\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111 0\r\n" +
            "c=IN IP4 0.0.0.0\r\n" +
            "a=ice-ufrag:ABCD\r\n" +
            "a=ice-pwd:0123456789abcdefghijklmn\r\n" +
            "a=setup:actpass\r\n" +
            "a=mid:1\r\n" +
            "a=sendonly\r\n" +
            "a=rtcp-mux\r\n" +
            "a=rtpmap:111 opus/48000/2\r\n" +
            "a=fmtp:111 minptime=10;useinbandfec=1\r\n" +
            "m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n" +
            "c=IN IP4 0.0.0.0\r\n" +
            "a=mid:2\r\n" +
            "a=sctp-port:5000\r\n";

        [TestMethod]
        public void ReadsTheOffer()
        {
            var offer = SessionDescription.Parse(Offer);

            CollectionAssert.AreEqual(new[] { "0", "1", "2" }, offer.BundleGroup.ToArray());
            Assert.AreEqual(3, offer.Media.Count);
            Assert.AreEqual("sendonly", offer.Media[0].GetDirection(offer));

            var video = offer.Media[0].GetFormats().Single();
            Assert.AreEqual(("H264", 90000, 1), (video.Name, video.ClockRate, video.Channels));
            Assert.AreEqual("1", video.GetParameters()["packetization-mode"]);
            CollectionAssert.AreEqual(new[] { "nack pli", "goog-remb" }, video.Feedback);

            // Opus of its rtpmap, PCMU of its static payload type alone
            var audio = offer.Media[1].GetFormats();
            Assert.AreEqual("111 opus/48000/2", audio[0].ToString());
            Assert.AreEqual("0 PCMU/8000", audio[1].ToString());

            // the session written as it was read
            Assert.AreEqual(Offer, offer.ToString());
        }

        [TestMethod]
        public async Task AnswersTheOffer()
        {
            using var connection = new PeerConnection();
            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(Offer));

            Assert.AreEqual("BUNDLE 0 1 2", answer.GetAttribute("group"));
            Assert.AreEqual(3, answer.Media.Count);

            var video = answer.Media[0];
            Assert.AreEqual(9, video.Port);
            Assert.AreEqual("recvonly", video.GetDirection(answer));
            Assert.AreEqual("active", video.GetAttribute("setup"));
            Assert.AreEqual("sha-256 " + connection.LocalFingerprint, video.GetAttribute("fingerprint"));
            Assert.AreEqual(connection.IceAgent.LocalUfrag, video.GetAttribute("ice-ufrag"));
            Assert.IsTrue(video.HasAttribute("rtcp-mux"));
            Assert.IsTrue(video.GetAttributes("candidate").Any());
            Assert.AreEqual("96 nack pli", video.GetAttributes("rtcp-fb").Single());
            Assert.AreEqual("96 profile-level-id=42e01f;level-asymmetry-allowed=1;packetization-mode=1", video.GetAttribute("fmtp"));

            CollectionAssert.AreEqual(new[] { "111", "0" }, answer.Media[1].FormatIds);
            Assert.IsFalse(answer.Media[1].HasAttribute("candidate"));

            // the data channels taken
            Assert.AreEqual(9, answer.Media[2].Port);
            Assert.AreEqual("2", answer.Media[2].Mid);
            Assert.AreEqual("5000", answer.Media[2].GetAttribute("sctp-port"));

            Assert.AreEqual(2, connection.Tracks.Count);
            Assert.IsTrue(connection.Tracks.All(t => t.Direction == MediaDirection.RecvOnly && t.CurrentDirection == MediaDirection.RecvOnly));
            Assert.AreEqual(PeerConnectionState.Connecting, connection.State);
        }

        [TestMethod]
        public async Task TakesTheMidExtensionAloneOfTheOffers()
        {
            using var connection = new PeerConnection();
            string offer = Offer.Replace("a=rtcp-mux\r\n", "a=rtcp-mux\r\na=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time\r\na=extmap:9 urn:ietf:params:rtp-hdrext:sdes:mid\r\n");
            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(offer));

            Assert.AreEqual("9 urn:ietf:params:rtp-hdrext:sdes:mid", answer.Media[0].GetAttributes("extmap").Single(), "of the offer's ID");
            Assert.AreEqual("9 urn:ietf:params:rtp-hdrext:sdes:mid", answer.Media[1].GetAttributes("extmap").Single());
            Assert.IsFalse(answer.Media[2].HasAttribute("extmap"), "of the data channels, none");
            Assert.IsFalse(SessionDescription.Parse(await new PeerConnection().CreateAnswerAsync(Offer)).Media.Any(m => m.HasAttribute("extmap")), "of an offer of none, none");
        }

        [TestMethod]
        public async Task TakesAMediaDescriptionOfTheBundleAlone()
        {
            // as Firefox offers each media description but the first of its kind: of a port of 0, and "a=bundle-only"
            string bundleOnly = Offer.Replace("m=audio 9 ", "m=audio 0 ").Replace("a=mid:1\r\n", "a=mid:1\r\na=bundle-only\r\n");
            using var connection = new PeerConnection();
            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(bundleOnly));

            Assert.AreEqual(9, answer.Media[1].Port, "taken, of the BUNDLE transport");
            Assert.AreEqual("BUNDLE 0 1 2", answer.GetAttribute("group"));
            Assert.AreEqual(2, connection.Tracks.Count);

            // of a port of 0 and no "a=bundle-only", rejected as before
            using var other = new PeerConnection();
            var rejected = SessionDescription.Parse(await other.CreateAnswerAsync(Offer.Replace("m=audio 9 ", "m=audio 0 ")));
            Assert.AreEqual(0, rejected.Media[1].Port);
            Assert.AreEqual(1, other.Tracks.Count);
        }

        [TestMethod]
        public async Task IsTheDtlsServerOfAnActiveOfferer()
        {
            using var connection = new PeerConnection();
            var answer = SessionDescription.Parse(await connection.CreateAnswerAsync(Offer.Replace("a=setup:actpass", "a=setup:active")));

            Assert.AreEqual("passive", answer.Media[0].GetAttribute("setup"));
        }
    }
}
