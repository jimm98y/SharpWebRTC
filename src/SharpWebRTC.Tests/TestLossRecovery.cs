using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>Recovering lost packets on the receiving side: NACKs for the gaps, and the retransmissions they bring.</summary>
    [TestClass]
    public class TestLossRecovery
    {
        // the sequence numbers a NACK asks for, decoded from its entries
        private static List<ushort> Asked(ReadOnlySpan<byte> packet, int length)
        {
            var asked = new List<ushort>();
            for (int at = 12; at + 4 <= length; at += 4)
            {
                ushort pid = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at));
                ushort blp = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at + 2));
                asked.Add(pid);
                for (int bit = 0; bit < 16; bit++)
                {
                    if ((blp & (1 << bit)) != 0)
                        asked.Add(unchecked((ushort)(pid + bit + 1)));
                }
            }
            return asked;
        }

        [TestMethod]
        public void NacksTheGapsAgainUntilTheyCome()
        {
            var nacks = new NackGenerator(7);
            var packet = new byte[12 + 4 * NackGenerator.MaxEntries];
            // across the wrap: 65534, 65535 and 2 missing from the run, and a gap 40 further on that needs an entry of its own
            foreach (ushort s in new ushort[] { 65530, 65531, 65532, 65533, 0, 1, 3, 4, 43 })
                nacks.Received(s);
            long now = 1_000_000;
            int length = nacks.Write(packet, 9, now);
            Assert.AreEqual(205, packet[1]);
            Assert.AreEqual(1, packet[0] & 0x1F);
            Assert.AreEqual(7u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8)));
            var expected = new ushort[] { 65534, 65535, 2 }.Concat(Enumerable.Range(5, 38).Select(i => (ushort)i)).ToList();
            CollectionAssert.AreEqual(expected, Asked(packet, length));

            Assert.AreEqual(0, nacks.Write(packet, 9, now + 50_000), "not asked again within 100 ms");
            nacks.Received(65535);
            nacks.Received(2);
            length = nacks.Write(packet, 9, now + 100_000);
            CollectionAssert.AreEqual(expected.Where(s => s != 65535 && s != 2).ToList(), Asked(packet, length), "of what came, nothing more");

            for (int i = 2; i < NackGenerator.MaxRetries; i++)
                Assert.IsTrue(nacks.Write(packet, 9, now + i * 100_000) > 0);
            Assert.AreEqual(0, nacks.Write(packet, 9, now + 20 * 100_000), "given up on, after its tries");
            Assert.AreEqual(0, nacks.Missing);
        }

        [TestMethod]
        public void NacksNoMoreThanTheWindow()
        {
            var nacks = new NackGenerator(7);
            nacks.Received(0);
            nacks.Received(10_000);
            Assert.AreEqual(NackGenerator.Window - 1, nacks.Missing);
            nacks.Received(10_001);
            Assert.AreEqual(NackGenerator.Window - 2, nacks.Missing, "the oldest, out of the window");
        }

        [TestMethod]
        public void ReordersOfItsDelay()
        {
            var handed = new List<ushort>();
            using var reorder = new ReorderBuffer(100, (track, buffer, length, arrival) => handed.Add(BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2))));
            void Insert(ushort sequence, long now)
            {
                var packet = new byte[20];
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
                reorder.Insert(null, sequence, packet, packet.Length, DateTime.UtcNow, now);
            }
            // across the wrap: while 65535 is late, what follows it is held; the duplicate 65535 and the too-late 65533 are dropped
            Insert(65533, 0);
            Insert(65534, 0);
            Insert(0, 10);
            Insert(1, 10);
            CollectionAssert.AreEqual(new ushort[] { 65533, 65534 }, handed);
            Assert.AreEqual(2, reorder.Held);
            Insert(65535, 20);
            Insert(65535, 20);
            Insert(65533, 20);
            CollectionAssert.AreEqual(new ushort[] { 65533, 65534, 65535, 0, 1 }, handed);

            // a gap that isn't filled: packets are held for the delay, then the gap is given up on
            Insert(3, 30);
            reorder.Tick(129);
            Assert.AreEqual(5, handed.Count);
            reorder.Tick(130);
            CollectionAssert.AreEqual(new ushort[] { 65533, 65534, 65535, 0, 1, 3 }, handed);
            Insert(2, 140);
            Assert.AreEqual(6, handed.Count, "given up on: too late");

            // on a jump past its window, what was held is delivered, and delivery continues from the jump
            Insert(5, 150);
            Insert(5000, 150);
            CollectionAssert.AreEqual(new ushort[] { 5, 5000 }, handed.Skip(6).ToArray());
        }

        [TestMethod]
        public async Task InOrderOfTheReorderDelay()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled), ReorderDelay = TimeSpan.FromMilliseconds(500) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentQueue<(ushort Sequence, byte First)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.SequenceNumber, e.Buffer[e.PayloadOffset]));
            int sent = 0;
            var dropped = new ConcurrentDictionary<ushort, bool>();
            offerer.DropOutgoing = sequence => Interlocked.Increment(ref sent) % 7 == 3 && dropped.TryAdd(sequence, true);
            for (int i = 0; i < 40; i++)
                Assert.IsTrue(offerer.SendRtp(video, new byte[] { (byte)i, 0 }, (uint)(i * 3000), true, 96));
            await TestPeers.Until(() => received.Count == 40, "every packet");
            // each in order, even though the lost packets arrived later over RTX
            CollectionAssert.AreEqual(Enumerable.Range(0, 40).Select(i => (byte)i).ToArray(), received.Select(r => r.First).ToArray());
            Assert.IsTrue(dropped.Count >= 5);
        }

        [TestMethod]
        public async Task LossesOfWhatIsReceivedAskedForAgain()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            string answer = await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync());
            StringAssert.Contains(answer, "a=rtcp-fb:96 nack\r\n", "of a receiver that asks again");
            offerer.SetAnswer(answer);
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentDictionary<ushort, int>();
            var payloads = new ConcurrentDictionary<ushort, byte[]>();
            answerer.RtpPacketReceived += (s, e) =>
            {
                received.AddOrUpdate(e.SequenceNumber, 1, (k, v) => v + 1);
                payloads[e.SequenceNumber] = e.Buffer.AsSpan(e.PayloadOffset, e.PayloadCount).ToArray();
                Assert.AreEqual(96, e.PayloadType);
                Assert.AreEqual(video.LocalSsrc, e.Ssrc);
            };
            // the 5th and the 6th packets are lost once
            var dropped = new ConcurrentDictionary<ushort, bool>();
            int sent = 0;
            ushort first = 0;
            offerer.DropOutgoing = sequence =>
            {
                int index = Interlocked.Increment(ref sent);
                if (index == 1)
                    first = sequence;
                return (index == 5 || index == 6) && dropped.TryAdd(sequence, true);
            };
            for (int i = 0; i < 20; i++)
                Assert.IsTrue(offerer.SendRtp(video, Enumerable.Repeat((byte)i, 100).ToArray(), (uint)(i * 3000), true, 96));
            await TestPeers.Until(() => received.Count == 20, "every packet, of the NACK of the lost");
            Assert.AreEqual(2, dropped.Count);
            Assert.IsTrue(received.Values.All(v => v == 1), "each once");
            // resent over RTX, and restored to the original packets
            Assert.AreEqual(2, offerer._rtxSent);
            for (int i = 0; i < 20; i++)
                CollectionAssert.AreEqual(Enumerable.Repeat((byte)i, 100).ToArray(), payloads[unchecked((ushort)(first + i))]);
        }

        [TestMethod]
        public async Task LossesOfRtxOfTheTimestampAndMarkerTheyWentOf()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentDictionary<ushort, (byte[] Payload, uint Timestamp, bool Marker)>();
            answerer.RtpPacketReceived += (s, e) => received[e.SequenceNumber] = (e.Buffer.AsSpan(e.PayloadOffset, e.PayloadCount).ToArray(), e.Timestamp, e.Marker);
            int sent = 0;
            ushort first = 0;
            offerer.DropOutgoing = sequence =>
            {
                int index = Interlocked.Increment(ref sent);
                if (index == 1)
                    first = sequence;
                return index == 5 || index == 6;
            };
            for (int i = 0; i < 20; i++)
                Assert.IsTrue(offerer.SendRtp(video, Enumerable.Repeat((byte)i, 100).ToArray(), (uint)(i * 3000), i % 2 == 0, 96));
            await TestPeers.Until(() => received.Count == 20, "every packet, of the NACK of the lost");
            Assert.AreEqual(2, offerer._rtxSent);
            for (int i = 0; i < 20; i++)
            {
                var packet = received[unchecked((ushort)(first + i))];
                CollectionAssert.AreEqual(Enumerable.Repeat((byte)i, 100).ToArray(), packet.Payload);
                Assert.AreEqual((uint)(i * 3000), packet.Timestamp);
                Assert.AreEqual(i % 2 == 0, packet.Marker);
            }
        }
    }
}
