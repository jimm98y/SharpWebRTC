using SharpWebRTC.SDP;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// What a hostile peer sends, and what it is not to get: NACKs that would have a track sent again and again, a description
    /// whose parsing was of its formats times its lines, and candidates trickled without end before the answer.
    /// </summary>
    [TestClass]
    public class TestSecurity
    {
        [TestMethod]
        public void APacketIsSentAgainOnceAWhile()
        {
            var sender = new RtpSender(1, 100, 16);
            byte[] packet = new byte[200];
            sender.Remember(100, packet, packet.Length);

            Assert.IsTrue(sender.TryRetransmit(100, out _, out int length, out _));
            Assert.AreEqual(200, length);
            Assert.IsFalse(sender.TryRetransmit(100, out _, out _, out _), "asked of again at once: the first answered alone");
            Assert.IsFalse(sender.TryRetransmit(101, out _, out _, out _), "of no packet kept");
        }

        [TestMethod]
        public void APacketIsKeptOfItsTimeAlone()
        {
            var sender = new RtpSender(1, 0, 512, keepSeconds: 0.05);
            byte[] packet = new byte[100];
            for (ushort sequence = 0; sequence < 10; sequence++)
                sender.Remember(sequence, packet, packet.Length);
            Assert.IsTrue(sender.TryGet(9, out byte[] kept, out _));
            System.Threading.Thread.Sleep(100);
            sender.Remember(10, packet, packet.Length);

            Assert.IsFalse(sender.TryGet(0, out _, out _), "of longer ago than it is kept for");
            Assert.IsFalse(sender.TryGet(9, out _, out _));
            Assert.IsTrue(sender.TryGet(10, out _, out _));
            sender.Remember(11, packet, packet.Length);
            Assert.IsTrue(sender.TryGet(11, out byte[] next, out _));
            Assert.AreSame(kept, next, "of the buffer let go, not one allocated");
        }

        [TestMethod]
        public void TheFreeBuffersAreOfTheRecentNeed()
        {
            // of 50 packets of a burst let go, then of one at a time for some periods: what was never taken is let go of them
            var sender = new RtpSender(1, 0, 512, keepSeconds: 0.05, trimSeconds: 0.2);
            byte[] packet = new byte[100];
            ushort sequence = 0;
            for (; sequence < 50; sequence++)
                sender.Remember(sequence, packet, packet.Length);
            System.Threading.Thread.Sleep(100);
            sender.Remember(sequence++, packet, packet.Length);
            Assert.IsTrue(sender.FreeBuffers >= 45, $"{sender.FreeBuffers} free of the burst let go");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 700)
            {
                sender.Remember(sequence++, packet, packet.Length);
                System.Threading.Thread.Sleep(10);
            }
            Assert.IsTrue(sender.FreeBuffers < 15, $"{sender.FreeBuffers} free of a packet at a time");
        }

        [TestMethod]
        public void RetransmissionsAreOfABudget()
        {
            var sender = new RtpSender(1, 0, 512, 50);
            byte[] packet = new byte[100];
            for (ushort sequence = 0; sequence < 512; sequence++)
                sender.Remember(sequence, packet, packet.Length);

            int sent = 0;
            for (ushort sequence = 0; sequence < 512; sequence++)
            {
                if (sender.TryRetransmit(sequence, out _, out _, out _))
                    sent++;
            }
            Assert.IsTrue(sent >= 50 && sent <= 52, $"of the budget of a second, not of every packet asked of: {sent}");
        }

        [TestMethod]
        public void ADescriptionTooLongIsRefused()
        {
            Assert.ThrowsExactly<ArgumentException>(() => SessionDescription.Parse("v=0\r\n" + new string('a', SessionDescription.MaxLength)));
        }

        [TestMethod]
        public void TheFormatsOfAHugeDescriptionAreReadOfOnePass()
        {
            // 20000 formats and 20000 lines: of a pass of each format over the lines, 400 million
            var sdp = new StringBuilder("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF ");
            sdp.Append(string.Join(" ", Enumerable.Repeat("1", 20000)));
            sdp.Append(" 96\r\n");
            for (int i = 0; i < 20000; i++)
                sdp.Append("a=x\r\n");
            sdp.Append("a=rtpmap:96 H264/90000\r\na=rtpmap:1 PCMU/99999999999\r\n");

            var watch = Stopwatch.StartNew();
            var formats = SessionDescription.Parse(sdp.ToString()).Media[0].GetFormats();
            watch.Stop();

            Assert.AreEqual("H264", formats.Single().Name, "of a clock rate that is no number, a format left out");
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
        }

        [TestMethod]
        public void CandidatesTrickledBeforeTheAnswerAreOfANumber()
        {
            using var connection = new PeerConnection();
            for (int i = 0; i < 100; i++)
                Assert.IsTrue(connection.AddRemoteCandidate($"candidate:{i} 1 udp 2130706431 192.0.2.1 {5000 + i} typ host"));
            Assert.IsFalse(connection.AddRemoteCandidate("candidate:999 1 udp 2130706431 192.0.2.1 6000 typ host"));
            Assert.IsFalse(new PeerConnection().AddRemoteCandidate("candidate:1 1 udp 1 " + new string('a', 5000) + " 1 typ host"), "of a length no candidate is of");
        }

        [TestMethod]
        public async Task RefusesAnOfferOfTooManyMediaDescriptions()
        {
            var sb = new StringBuilder(TestSdp.Offer);
            for (int i = 3; i < 300; i++)
                sb.Append("m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:").Append(i).Append("\r\na=sendonly\r\na=rtpmap:96 H264/90000\r\n");
            using var connection = new PeerConnection();
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => connection.CreateAnswerAsync(sb.ToString()));
            Assert.AreEqual(0, connection.Tracks.Count);
        }

        [TestMethod]
        public async Task RefusesAFingerprintOfNoHashOfNothingChanged()
        {
            string malformed = TestSdp.Offer.Replace("a=fingerprint:sha-256 ", "a=fingerprint:sha-256");
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => new PeerConnection().CreateAnswerAsync(malformed));

            using var offerer = new PeerConnection();
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000 });
            string answer = await new PeerConnection().CreateAnswerAsync(await offerer.CreateOfferAsync());
            Assert.ThrowsExactly<ArgumentException>(() => offerer.SetAnswer(answer.Replace("a=fingerprint:sha-256 ", "a=fingerprint:sha-256")));
            Assert.IsNull(video.CurrentDirection, "the track as it was");
            Assert.AreEqual(SignalingState.HaveLocalOffer, offerer.SignalingState);
        }
    }
}
