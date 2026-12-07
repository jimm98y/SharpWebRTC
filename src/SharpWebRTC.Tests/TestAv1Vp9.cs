using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// AV1 temporal units sent of <see cref="Av1Packetizer"/>, VP9 frames of <see cref="Vp9Packetizer"/> and VP8 of
    /// <see cref="Vp8Packetizer"/>, put together again of their depacketizers: OBUs aggregated and fragmented, a frame
    /// larger than a packet fragmented, and one of a packet lost dropped.
    /// </summary>
    [TestClass]
    public class TestAv1Vp9
    {
        private static byte[] Filler(int length, int seed)
        {
            var data = new byte[length];
            new Random(seed).NextBytes(data);
            return data;
        }

        private static byte[] Leb128(int value)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                bytes.Add(value != 0 ? (byte)(b | 0x80) : b);
            }
            while (value != 0);
            return bytes.ToArray();
        }

        // an OBU of the low overhead bitstream format: its header, of its size field, an extension where given, the size, the payload
        private static byte[] Obu(int type, byte[] payload, byte? extension = null) =>
            new[] { (byte)((type << 3) | 0x02 | (extension != null ? 0x04 : 0)) }
                .Concat(extension != null ? new[] { extension.Value } : Array.Empty<byte>())
                .Concat(Leb128(payload.Length)).Concat(payload).ToArray();

        private static readonly byte[] TemporalDelimiter = { 0x12, 0x00 };

        private static async Task<(PeerConnection Sender, PeerConnection Receiver, MediaTrack Track, ConcurrentQueue<(byte[] Payload, ushort Sequence, uint Timestamp, bool Marker)> Payloads)> Connect(string codec)
        {
            var sender = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            var receiver = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var track = sender.AddTrack("video", new RtpFormat { PayloadType = 96, Name = codec, ClockRate = 90000, Parameters = codec == "VP9" ? "profile-id=0" : null });
            var payloads = new ConcurrentQueue<(byte[], ushort, uint, bool)>();
            receiver.RtpPacketReceived += (s, e) => payloads.Enqueue((e.Buffer.AsSpan(e.PayloadOffset, e.PayloadCount).ToArray(), e.SequenceNumber, e.Timestamp, e.Marker));
            sender.SetAnswer(await receiver.CreateAnswerAsync(await sender.CreateOfferAsync()));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (sender.State != PeerConnectionState.Connected || receiver.State != PeerConnectionState.Connected)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, "both to connect");
                await Task.Delay(20);
            }
            return (sender, receiver, track, payloads);
        }

        private static async Task<(byte[] Payload, ushort Sequence, uint Timestamp, bool Marker)[]> Received(ConcurrentQueue<(byte[] Payload, ushort Sequence, uint Timestamp, bool Marker)> payloads, int markers)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (payloads.Count(p => p.Marker) < markers)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, $"{markers} marked packets, of {payloads.Count(p => p.Marker)}");
                await Task.Delay(20);
            }
            return payloads.ToArray();
        }

        [TestMethod]
        public async Task TemporalUnitsOfAv1ArriveAsTheyWereSent()
        {
            var (sender, receiver, track, payloads) = await Connect("AV1");
            using (sender)
            using (receiver)
            {
                // a sequence header, a frame larger than a packet, one of an extension, and padding, which is not sent
                byte[] sequenceHeader = Obu(1, Filler(12, 1));
                byte[] key = Obu(6, Filler(5000, 2));
                byte[] layer = Obu(6, Filler(300, 3), extension: 0x08);
                byte[] padding = Obu(15, new byte[20]);
                byte[] first = TemporalDelimiter.Concat(sequenceHeader).Concat(key).Concat(layer).Concat(padding).ToArray();
                byte[] next = TemporalDelimiter.Concat(Obu(6, Filler(200, 4))).ToArray();

                var packetizer = new Av1Packetizer();
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(first, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= Av1Packetizer.DefaultMaxPayload));
                Assert.IsTrue(packets.Length >= 6, "the frame of 5000 bytes in fragments");
                Assert.AreEqual(0x08, packets[0].Payload[0] & 0x08, "N: of a sequence header, the start of a coded video sequence");
                Assert.IsTrue(packets.Skip(1).All(p => (p.Payload[0] & 0x08) == 0), "N on the first packet alone");
                CollectionAssert.AreEqual(new[] { false, true }, packets.Where(p => p.Timestamp == 3000).Select(p => p.Marker).Distinct().ToArray());
                for (int i = 1; i < packets.Length; i++)
                    Assert.AreEqual((packets[i - 1].Payload[0] & 0x40) != 0, (packets[i].Payload[0] & 0x80) != 0, "Z of a fragment after Y");

                var depacketizer = new Av1Depacketizer();
                var units = new List<byte[]>();
                foreach (var p in packets)
                    if (depacketizer.Add(p.Payload, p.Sequence, p.Timestamp, p.Marker) == AccessUnitState.Complete)
                        units.Add(depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());
                Assert.AreEqual(2, units.Count);
                CollectionAssert.AreEqual(TemporalDelimiter.Concat(sequenceHeader).Concat(key).Concat(layer).ToArray(), units[0]);
                CollectionAssert.AreEqual(next, units[1]);
            }
        }

        [TestMethod]
        public void ATemporalUnitOfAv1OfAPacketLostIsDropped()
        {
            var depacketizer = new Av1Depacketizer();
            // a frame OBU of no size field, in two fragments: the second lost
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x40, 3, 0x30, 1, 2 }, 10, 3000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x80, 2, 5, 6 }, 12, 3000, true));

            // W of 1: the element of no length
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 0x30, 1, 2 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 0x12, 0, 0x32, 2, 1, 2 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());

            // a fragment's continuation of no start
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x90, 1, 2 }, 14, 9000, true));
            // a fragment that was to go on, in the last packet
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x50, 0x30, 1 }, 15, 12000, true));
            // a marker lost: of the next temporal unit's timestamp, the last one dropped
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x10, 0x30, 1 }, 16, 15000, false));
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x10, 0x30, 2 }, 17, 18000, false));
        }

        // a frame of VP9 of the uncompressed header of a key frame (VP9 6.2), profile 0, of its size; else of an inter frame
        private static byte[] Vp9Frame(bool key, int width, int height, int length, int seed)
        {
            var frame = Filler(length, seed);
            if (!key)
            {
                frame[0] = 0x86; // frame_marker, profile 0, frame_type 1, show_frame
                return frame;
            }
            int bit = 0;
            void Put(int value, int n)
            {
                for (int i = n - 1; i >= 0; i--, bit++)
                    frame[bit >> 3] = (byte)((frame[bit >> 3] & ~(0x80 >> (bit & 7))) | (((value >> i) & 1) << (7 - (bit & 7))));
            }
            Put(2, 2); Put(0, 2); Put(0, 1); Put(0, 1); Put(1, 1); Put(0, 1); // frame_marker, profile, show_existing_frame, KEY_FRAME, show_frame, error_resilient_mode
            Put(0x498342, 24);
            Put(1, 3); Put(0, 1); // color_space BT.601, color_range
            Put(width - 1, 16); Put(height - 1, 16);
            return frame;
        }

        [TestMethod]
        public async Task FramesOfVp9ArriveAsTheyWereSent()
        {
            var (sender, receiver, track, payloads) = await Connect("VP9");
            using (sender)
            using (receiver)
            {
                byte[] key = Vp9Frame(true, 640, 480, 5000, 1);
                byte[] next = Vp9Frame(false, 0, 0, 300, 2);
                var packetizer = new Vp9Packetizer();
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(key, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= Vp9Packetizer.DefaultMaxPayload));
                var keyPackets = packets.Where(p => p.Timestamp == 3000).ToArray();
                Assert.AreEqual(5, keyPackets.Length, "the key frame in fragments");
                Assert.AreEqual(0x80 | 0x08 | 0x02, keyPackets[0].Payload[0], "I, B and V: not P, of a key frame");
                CollectionAssert.AreEqual(new byte[] { 0x10, 640 >> 8, 640 & 0xFF, 480 >> 8, 480 & 0xFF }, keyPackets[0].Payload.AsSpan(3, 5).ToArray(), "the scalability structure: one layer, its size");
                Assert.AreEqual(0x80 | 0x04, keyPackets.Last().Payload[0], "E on the last");
                Assert.IsTrue(keyPackets.Skip(1).Take(3).All(p => p.Payload[0] == 0x80));
                var inter = packets.Single(p => p.Timestamp == 6000).Payload;
                Assert.AreEqual(0x80 | 0x40 | 0x08 | 0x04, inter[0], "I, P, B, E");
                int PictureId(byte[] payload) => ((payload[1] & 0x7F) << 8) | payload[2];
                Assert.AreEqual((PictureId(keyPackets[0].Payload) + 1) & 0x7FFF, PictureId(inter));
                Assert.IsTrue(keyPackets.All(p => PictureId(p.Payload) == PictureId(keyPackets[0].Payload)));

                var depacketizer = new Vp9Depacketizer();
                var frames = new List<byte[]>();
                foreach (var p in packets)
                    if (depacketizer.Add(p.Payload, p.Sequence, p.Timestamp, p.Marker) == AccessUnitState.Complete)
                        frames.Add(depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());
                Assert.AreEqual(2, frames.Count);
                CollectionAssert.AreEqual(key, frames[0]);
                CollectionAssert.AreEqual(next, frames[1]);
            }
        }

        [TestMethod]
        public void AFrameOfVp9OfAPacketLostIsDropped()
        {
            var depacketizer = new Vp9Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x88, 0x80, 1, 1, 2 }, 10, 3000, false));
            // 11 lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x84, 0x80, 1, 5, 6 }, 12, 3000, true));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0xCC, 0x80, 2, 7, 8 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());

            // of descriptors of every field: L of TL0PICIDX, a picture ID of 7 bits, a scalability structure of G, of a P_DIFF
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0xAE, 0x05, 0x00, 0x07, 0x18, 0, 64, 0, 48, 1, 0x04, 1, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());

            // a first packet of no B: its start lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x84, 0x80, 4, 1 }, 15, 12000, true));
        }

        [TestMethod]
        public async Task FramesOfVp8ArriveAsTheyWereSent()
        {
            var (sender, receiver, track, payloads) = await Connect("VP8");
            using (sender)
            using (receiver)
            {
                // a key frame's tag, P of 0, then the start code; a frame not a key frame, P of 1
                byte[] key = new byte[] { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A }.Concat(Filler(5000, 1)).ToArray();
                byte[] next = new byte[] { 0x31 }.Concat(Filler(300, 2)).ToArray();
                var packetizer = new Vp8Packetizer();
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(key, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= Vp8Packetizer.DefaultMaxPayload));
                var keyPackets = packets.Where(p => p.Timestamp == 3000).ToArray();
                Assert.AreEqual(5, keyPackets.Length, "the key frame in fragments");
                Assert.AreEqual(0x90, keyPackets[0].Payload[0], "X and S of partition 0 on the first");
                Assert.IsTrue(keyPackets.Skip(1).All(p => p.Payload[0] == 0x80), "X alone on the rest");
                Assert.IsTrue(packets.All(p => p.Payload[1] == 0x80 && (p.Payload[2] & 0x80) != 0), "I, a picture ID of 15 bits");
                Assert.IsTrue(keyPackets.Take(4).All(p => !p.Marker) && keyPackets[4].Marker, "the last marked");
                var inter = packets.Single(p => p.Timestamp == 6000).Payload;
                Assert.AreEqual(0x90, inter[0]);
                int PictureId(byte[] payload) => ((payload[2] & 0x7F) << 8) | payload[3];
                Assert.AreEqual((PictureId(keyPackets[0].Payload) + 1) & 0x7FFF, PictureId(inter));
                Assert.IsTrue(keyPackets.All(p => PictureId(p.Payload) == PictureId(keyPackets[0].Payload)));

                var depacketizer = new Vp8Depacketizer();
                var frames = new List<byte[]>();
                foreach (var p in packets)
                    if (depacketizer.Add(p.Payload, p.Sequence, p.Timestamp, p.Marker) == AccessUnitState.Complete)
                        frames.Add(depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());
                Assert.AreEqual(2, frames.Count);
                CollectionAssert.AreEqual(key, frames[0]);
                CollectionAssert.AreEqual(next, frames[1]);
            }
        }

        [TestMethod]
        public void AFrameOfVp8OfAPacketLostIsDropped()
        {
            var depacketizer = new Vp8Depacketizer();
            Assert.AreEqual(AccessUnitState.Incomplete, depacketizer.Add(new byte[] { 0x90, 0x80, 0x80, 1, 1, 2 }, 10, 3000, false));
            // 11 lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x80, 0x80, 0x80, 1, 5, 6 }, 12, 3000, true));
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x90, 0x80, 0x80, 2, 7, 8 }, 13, 6000, true), "the next one whole");
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());

            // of no X; of a descriptor of every field: a picture ID of 7 bits, TL0PICIDX, TID and KEYIDX
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x10, 9 }, 14, 9000, true));
            CollectionAssert.AreEqual(new byte[] { 9 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());
            Assert.AreEqual(AccessUnitState.Complete, depacketizer.Add(new byte[] { 0x90, 0xF0, 0x05, 0x01, 0x40, 3 }, 15, 12000, true));
            CollectionAssert.AreEqual(new byte[] { 3 }, depacketizer.Buffer.AsSpan(0, depacketizer.Length).ToArray());

            // a first packet of S of a partition not 0: the frame's start lost
            Assert.AreEqual(AccessUnitState.Lost, depacketizer.Add(new byte[] { 0x91, 0x80, 0x80, 4, 1 }, 16, 15000, true));
        }
    }
}
