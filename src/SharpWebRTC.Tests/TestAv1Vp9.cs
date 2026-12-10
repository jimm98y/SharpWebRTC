using SharpRTP;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// AV1 temporal units, VP9 frames and VP8 frames sent with SharpRTP's packetizers over a connection and reassembled with
    /// its depacketizers: OBUs aggregated and fragmented, and a frame larger than a packet fragmented.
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

        // an OBU in the low overhead bitstream format: its header (with the size field flag set), the extension if given, the size, the payload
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
                // a sequence header, a frame larger than a packet, a frame with an extension, and padding, which is not sent
                byte[] sequenceHeader = Obu(1, Filler(12, 1));
                byte[] key = Obu(6, Filler(5000, 2));
                byte[] layer = Obu(6, Filler(300, 3), extension: 0x08);
                byte[] padding = Obu(15, new byte[20]);
                byte[] first = TemporalDelimiter.Concat(sequenceHeader).Concat(key).Concat(layer).Concat(padding).ToArray();
                byte[] next = TemporalDelimiter.Concat(Obu(6, Filler(200, 4))).ToArray();

                var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("AV1", 90000));
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(first, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= writer.MaxPayload));
                Assert.IsTrue(packets.Length >= 6, "the frame of 5000 bytes in fragments");
                Assert.AreEqual(0x08, packets[0].Payload[0] & 0x08, "N: of a sequence header, the start of a coded video sequence");
                Assert.IsTrue(packets.Skip(1).All(p => (p.Payload[0] & 0x08) == 0), "N on the first packet alone");
                CollectionAssert.AreEqual(new[] { false, true }, packets.Where(p => p.Timestamp == 3000).Select(p => p.Marker).Distinct().ToArray());
                for (int i = 1; i < packets.Length; i++)
                    Assert.AreEqual((packets[i - 1].Payload[0] & 0x40) != 0, (packets[i].Payload[0] & 0x80) != 0, "Z of a fragment after Y");

                var units = FrameList.Of("AV1", packets);
                Assert.AreEqual(2, units.Count);
                CollectionAssert.AreEqual(TemporalDelimiter.Concat(sequenceHeader).Concat(key).Concat(layer).ToArray(), units[0]);
                CollectionAssert.AreEqual(next, units[1]);
            }
        }

        // a VP9 frame: for a key frame, the uncompressed header (VP9 6.2) with profile 0 and the frame size; otherwise an inter frame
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
                var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("VP9", 90000));
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(key, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= writer.MaxPayload));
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

                var frames = FrameList.Of("VP9", packets);
                Assert.AreEqual(2, frames.Count);
                CollectionAssert.AreEqual(key, frames[0]);
                CollectionAssert.AreEqual(next, frames[1]);
            }
        }

        [TestMethod]
        public async Task FramesOfVp8ArriveAsTheyWereSent()
        {
            var (sender, receiver, track, payloads) = await Connect("VP8");
            using (sender)
            using (receiver)
            {
                // a key frame's tag with P set to 0, then the start code; an inter frame, with P set to 1
                byte[] key = new byte[] { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A }.Concat(Filler(5000, 1)).ToArray();
                byte[] next = new byte[] { 0x31 }.Concat(Filler(300, 2)).ToArray();
                var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat("VP8", 90000));
                var writer = new TrackWriter(sender, track, 96);
                Assert.IsTrue(packetizer.Packetize(key, 3000, writer));
                Assert.IsTrue(packetizer.Packetize(next, 6000, writer));
                var packets = await Received(payloads, 2);

                Assert.IsTrue(packets.All(p => p.Payload.Length <= writer.MaxPayload));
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

                var frames = FrameList.Of("VP8", packets);
                Assert.AreEqual(2, frames.Count);
                CollectionAssert.AreEqual(key, frames[0]);
                CollectionAssert.AreEqual(next, frames[1]);
            }
        }
    }
}
