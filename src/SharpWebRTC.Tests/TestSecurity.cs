using SharpWebRTC.SDP;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text;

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

            Assert.IsTrue(sender.TryRetransmit(100, out _, out int length));
            Assert.AreEqual(200, length);
            Assert.IsFalse(sender.TryRetransmit(100, out _, out _), "asked of again at once: the first answered alone");
            Assert.IsFalse(sender.TryRetransmit(101, out _, out _), "of no packet kept");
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
                if (sender.TryRetransmit(sequence, out _, out _))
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
    }
}
