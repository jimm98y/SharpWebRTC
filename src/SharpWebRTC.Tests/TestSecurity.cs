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

        [TestMethod]
        public async Task RefusesAnUnencryptedSrtcpOfAForgedTag()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000 });
            var reports = new System.Collections.Concurrent.ConcurrentQueue<uint>();
            answerer.RtcpPacketReceived += (s, e) => { foreach (var r in e.SenderReports) reports.Enqueue(r.SSRC); };
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (answerer.State != PeerConnectionState.Connected && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.AreEqual(PeerConnectionState.Connected, answerer.State);

            // of the offerer's ICE path, of no key: a sender report, a tag of garbage, the E flag clear (RFC 7714 9.1)
            byte[] forged = new byte[28 + 16 + 4];
            forged[0] = 0x80;
            forged[1] = 200;
            forged[3] = 6;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(forged.AsSpan(4), 0xDEADBEEF);
            forged.AsSpan(28, 16).Fill(0xAA);
            forged[47] = 5;
            offerer.IceAgent.Send(forged, 0, forged.Length);
            await Task.Delay(300);
            Assert.IsFalse(reports.Contains(0xDEADBEEF));
        }
    }
}
