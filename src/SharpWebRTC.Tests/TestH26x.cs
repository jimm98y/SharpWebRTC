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
    /// H.264 and H.265 access units sent with SharpRTP's packetizer over a connection and reassembled with its depacketizer:
    /// parameter sets aggregated, and a slice larger than a packet fragmented.
    /// </summary>
    [TestClass]
    public class TestH26x
    {
        private static byte[] Nal(byte first, byte second, int length, int seed)
        {
            var nal = new byte[length];
            new Random(seed).NextBytes(nal);
            nal[0] = first;
            if (length > 1)
                nal[1] = second;
            // no start code inside it: each 0 becomes 1
            for (int i = 2; i < length; i++)
                if (nal[i] == 0)
                    nal[i] = 1;
            return nal;
        }

        // with 3- or 4-byte start codes as requested; the depacketizer writes 4-byte ones
        private static byte[] AnnexB(IEnumerable<byte[]> nals, bool shortCodes = false) =>
            nals.SelectMany(n => (shortCodes ? new byte[] { 0, 0, 1 } : new byte[] { 0, 0, 0, 1 }).Concat(n)).ToArray();

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AccessUnitsArriveAsTheyWereSent(bool h265)
        {
            using var sender = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var receiver = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var format = new RtpFormat { PayloadType = 96, Name = h265 ? "H265" : "H264", ClockRate = 90000, Parameters = h265 ? null : "packetization-mode=1" };
            var track = sender.AddTrack("video", format);
            var payloads = new ConcurrentQueue<(byte[] Payload, ushort Sequence, uint Timestamp, bool Marker)>();
            receiver.RtpPacketReceived += (s, e) => payloads.Enqueue((e.Buffer.AsSpan(e.PayloadOffset, e.PayloadCount).ToArray(), e.SequenceNumber, e.Timestamp, e.Marker));
            sender.SetAnswer(await receiver.CreateAnswerAsync(await sender.CreateOfferAsync()));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (sender.State != PeerConnectionState.Connected || receiver.State != PeerConnectionState.Connected)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, "both to connect");
                await Task.Delay(20);
            }

            // parameter sets and a key frame larger than a packet; then a small picture with short start codes
            byte[][] key = h265
                ? new[] { Nal(32 << 1, 1, 24, 1), Nal(33 << 1, 1, 40, 2), Nal(34 << 1, 1, 8, 3), Nal(19 << 1, 1, 5000, 4) }
                : new[] { Nal(0x67, 0x42, 12, 1), Nal(0x68, 0xCE, 4, 2), Nal(0x65, 0x88, 5000, 3) };
            byte[][] next = h265 ? new[] { Nal(1 << 1, 1, 300, 5) } : new[] { Nal(0x41, 0x9A, 300, 4) };
            var packetizer = RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat(format.Name, format.ClockRate, 1, format.Parameters));
            var writer = new TrackWriter(sender, track, 96);
            Assert.IsTrue(packetizer.Packetize(AnnexB(key), 3000, writer));
            Assert.IsTrue(packetizer.Packetize(AnnexB(next, shortCodes: true), 6000, writer));

            int expected = 1 + (int)Math.Ceiling(key.Last().Length / (double)(writer.MaxPayload - (h265 ? 3 : 2))) + 1;
            while (payloads.Count < expected)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, $"{expected} packets, of {payloads.Count}");
                await Task.Delay(20);
            }
            var packets = payloads.ToArray();
            Assert.AreEqual(expected, packets.Length, "the parameter sets in one packet, the key frame's slice in fragments, the next picture in one");
            Assert.AreEqual(h265 ? 48 : 24, h265 ? (packets[0].Payload[0] >> 1) & 0x3F : packets[0].Payload[0] & 0x1F, "an aggregate first");
            Assert.IsTrue(packets.All(p => p.Payload.Length <= writer.MaxPayload));
            CollectionAssert.AreEqual(new[] { false, true }, packets.Where(p => p.Timestamp == 3000).Select(p => p.Marker).Distinct().ToArray());

            var units = FrameList.Of(format.Name, packets);
            Assert.AreEqual(2, units.Count);
            CollectionAssert.AreEqual(AnnexB(key), units[0]);
            CollectionAssert.AreEqual(AnnexB(next), units[1]);
        }
    }
}
