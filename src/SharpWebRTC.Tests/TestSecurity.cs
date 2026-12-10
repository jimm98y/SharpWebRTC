using SharpWebRTC.SDP;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// What a hostile peer may send, and what it must not get from it: NACKs that would have a track resent again and again, a
    /// description whose parsing took its formats times its lines, and endless candidates trickled before the answer.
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

            Assert.IsTrue(sender.TryRetransmit(100, out _, out int length, out _, out _));
            Assert.AreEqual(200, length);
            Assert.IsFalse(sender.TryRetransmit(100, out _, out _, out _, out _), "asked of again at once: the first answered alone");
            Assert.IsFalse(sender.TryRetransmit(101, out _, out _, out _, out _), "of no packet kept");
        }

        [TestMethod]
        public void APayloadSentToManyIsKeptOnce()
        {
            var senders = Enumerable.Range(0, 4).Select(i => new RtpSender((uint)i, 5, 16)).ToArray();
            byte[] payload = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
            foreach (var sender in senders.Take(3))
                sender.Remember(5, 0xE0, 3000, payload);
            // different bytes with the same fingerprint: it gets a copy of its own, not the others' shared one
            byte[] other = (byte[])payload.Clone();
            other[100]++;
            senders[3].Remember(5, 0xE0, 3000, other);

            var kept = senders.Select(s =>
            {
                Assert.IsTrue(s.TryRetransmit(5, out byte[] header, out _, out bool isProtected, out ReadOnlyMemory<byte> p));
                Assert.IsFalse(isProtected);
                Assert.AreEqual(0xE0, header[1]);
                Assert.AreEqual(3000u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)));
                Assert.IsTrue(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(p, out ArraySegment<byte> segment));
                return (p.ToArray(), segment.Array);
            }).ToArray();
            CollectionAssert.AreEqual(payload, kept[0].Item1);
            CollectionAssert.AreEqual(payload, kept[1].Item1);
            CollectionAssert.AreEqual(other, kept[3].Item1);
            Assert.AreNotSame(kept[0].Array, kept[1].Array, "the first of its own: of one viewer, no copy shared");
            Assert.AreSame(kept[1].Array, kept[2].Array, "the second's copy of the others");
            Assert.AreNotSame(kept[1].Array, kept[3].Array);
        }

#if NET
        [TestMethod]
        public void AStreamSentToManyAllocatesNothing()
        {
            // a camera with four viewers: each viewer keeps each packet, sharing one copy that comes from a pool
            // rather than being allocated per packet
            var senders = Enumerable.Range(0, 4).Select(i => new RtpSender((uint)i, 0, 16)).ToArray();
            byte[][] payloads = Enumerable.Range(0, 40).Select(n => Enumerable.Range(0, 1000 + n).Select(i => (byte)(i * 7 + n)).ToArray()).ToArray();
            void Send(int sequence)
            {
                byte[] payload = payloads[sequence % payloads.Length];
                foreach (var sender in senders)
                    sender.Remember((ushort)sequence, 0xE0, (uint)sequence * 3000, payload);
            }

            int sequence = 0;
            for (; sequence < 200; sequence++)
                Send(sequence);
            long allocated = -1;
            for (int round = 0; round < 5 && allocated != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1000; i++, sequence++)
                    Send(sequence);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.AreEqual(0, allocated);

            // and although the copies are reused again and again, what is kept is still the packet's own payload
            int last = sequence - 1;
            foreach (var sender in senders)
            {
                Assert.IsTrue(sender.TryRetransmit((ushort)last, out _, out _, out _, out ReadOnlyMemory<byte> kept));
                CollectionAssert.AreEqual(payloads[last % payloads.Length], kept.ToArray());
            }
        }

        [TestMethod]
        public void ABurstAfterTheFreeBuffersWereTrimmedAllocatesNothing()
        {
            // a burst's buffers are released, then trimmed while packets come one at a time: they go back to the
            // process's shared pool, which serves the next burst
            var sender = new RtpSender(1, 0, 512, keepSeconds: 0.05, trimSeconds: 0.2);
            byte[] packet = new byte[100];
            ushort sequence = 0;
            void Burst()
            {
                for (int i = 0; i < 50; i++)
                    sender.Remember(sequence++, packet, packet.Length);
            }
            Burst();
            System.Threading.Thread.Sleep(100);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 700)
            {
                sender.Remember(sequence++, packet, packet.Length);
                System.Threading.Thread.Sleep(10);
            }
            Assert.IsTrue(sender.FreeBuffers < 15, $"{sender.FreeBuffers} free of a packet at a time");

            long before = GC.GetAllocatedBytesForCurrentThread();
            Burst();
            Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }

#endif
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
            // a burst of 50 packets is released, then packets come one at a time for several periods: the free buffers
            // that were never taken are released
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
                if (sender.TryRetransmit(sequence, out _, out _, out _, out _))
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
            // 20000 formats and 20000 lines: a pass over the lines for each format would take 400 million steps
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
