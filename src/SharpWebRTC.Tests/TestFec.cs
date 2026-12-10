using System;
using System.Buffers.Binary;
using System.Linq;

namespace SharpWebRTC.Tests
{
    /// <summary>FEC on the receiving side: ULPFEC (RFC 5109) recovering one of the packets it protects, and RED (RFC 2198) parsing.</summary>
    [TestClass]
    public class TestFec
    {
        private static byte[] Media(ushort sequence, uint timestamp, bool marker, int payloadLength, byte fill)
        {
            var packet = new byte[12 + payloadLength];
            packet[0] = 0x80;
            packet[1] = (byte)((marker ? 0x80 : 0) | 96);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 0x1234);
            for (int i = 12; i < packet.Length; i++)
                packet[i] = (byte)(fill + i);
            return packet;
        }

        // the payload of a FEC packet protecting the given packets, as a sender builds it (RFC 5109 7.3), with a 16-bit mask
        private static byte[] Fec(ushort baseSequence, params byte[][] packets)
        {
            int protection = packets.Max(p => p.Length - 12);
            var fec = new byte[10 + 4 + protection];
            int length = 0;
            uint timestamp = 0;
            ushort mask = 0;
            foreach (var p in packets)
            {
                fec[0] ^= p[0];
                fec[1] ^= p[1];
                timestamp ^= BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4));
                length ^= p.Length - 12;
                for (int i = 12; i < p.Length; i++)
                    fec[14 + i - 12] ^= p[i];
                mask |= (ushort)(0x8000 >> (ushort)(BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) - baseSequence));
            }
            fec[0] &= 0x3F;
            BinaryPrimitives.WriteUInt16BigEndian(fec.AsSpan(2), baseSequence);
            BinaryPrimitives.WriteUInt32BigEndian(fec.AsSpan(4), timestamp);
            BinaryPrimitives.WriteUInt16BigEndian(fec.AsSpan(8), (ushort)length);
            BinaryPrimitives.WriteUInt16BigEndian(fec.AsSpan(10), (ushort)protection);
            BinaryPrimitives.WriteUInt16BigEndian(fec.AsSpan(12), mask);
            return fec;
        }

        [TestMethod]
        public void UlpfecRecoversThePacketMissing()
        {
            // across the sequence number wrap, each packet with its own length and marker
            var a = Media(65534, 1000, false, 300, 1);
            var b = Media(65535, 1000, false, 120, 2);
            var c = Media(0, 1000, true, 200, 3);
            var fec = Fec(65534, a, b, c);
            using var receiver = new UlpfecReceiver();
            receiver.Add(65534, a);
            receiver.Add(0, c);
            var recovered = new byte[1500];
            int length = receiver.Recover(fec, 0x1234, recovered);
            CollectionAssert.AreEqual(b, recovered.Take(length).ToArray());
            Assert.AreEqual(0, receiver.Recover(fec, 0x1234, recovered), "of none missing now, none");
        }

        [TestMethod]
        public void UlpfecRecoversNothingOfTwoMissing()
        {
            var a = Media(10, 1, false, 100, 1);
            var b = Media(11, 1, false, 100, 2);
            var c = Media(12, 2, true, 100, 3);
            using var receiver = new UlpfecReceiver();
            receiver.Add(10, a);
            Assert.AreEqual(0, receiver.Recover(Fec(10, a, b, c), 0x1234, new byte[1500]));
        }

        [TestMethod]
        public void RedOfARedundantBlock()
        {
            // a 3-byte redundant block of payload type 111, 960 timestamp units earlier; then a 2-byte primary block
            byte[] payload = { 0x80 | 111, 960 >> 6, (960 & 0x3F) << 2, 3, 111, 1, 2, 3, 9, 8 };
            Assert.IsTrue(Red.Parse(payload, out int primaryType, out int primaryOffset, out int primaryLength,
                out int redundantType, out int timestampOffset, out int redundantOffset, out int redundantLength));
            Assert.AreEqual((111, 8, 2), (primaryType, primaryOffset, primaryLength));
            Assert.AreEqual((111, 960, 5, 3), (redundantType, timestampOffset, redundantOffset, redundantLength));

            // for video, only the primary block
            Assert.IsTrue(Red.Parse(new byte[] { 96, 7, 7 }, out primaryType, out primaryOffset, out primaryLength, out _, out _, out _, out redundantLength));
            Assert.AreEqual((96, 1, 2, -1), (primaryType, primaryOffset, primaryLength, redundantLength));
            Assert.IsFalse(Red.Parse(new byte[] { 0x80 | 111, 0, 0 }, out _, out _, out _, out _, out _, out _, out _), "a header cut short");
        }
    }
}
