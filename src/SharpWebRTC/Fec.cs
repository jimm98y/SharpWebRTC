// SharpWebRTC
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Buffers;
using System.Buffers.Binary;

namespace SharpWebRTC
{
    /// <summary>
    /// Keeps the recent media packets from one of the peer's sources and recovers a lost one from a ULPFEC packet (RFC 5109):
    /// when exactly one of the packets in the FEC packet's mask is missing and the rest are kept, the missing packet is the
    /// XOR of the FEC packet's level 0 and the others. The only allocations are the slot buffers, rented once from the array pool.
    /// </summary>
    internal sealed class UlpfecReceiver : IDisposable
    {
        public const int Slots = 128;
        private const int FecHeaderLength = 10;

        private readonly byte[][] _packets = new byte[Slots][];
        private readonly int[] _lengths = new int[Slots];
        private readonly long[] _sequences = new long[Slots];
        private long _highest = -1;

        public UlpfecReceiver()
        {
            for (int i = 0; i < Slots; i++)
                _sequences[i] = -1;
        }

        private long Unwrap(ushort sequence) => _highest < 0 ? sequence : _highest + (short)(ushort)(sequence - (ushort)_highest);

        /// <summary>Keeps a media packet from the source, as it was before RED encapsulation, so FEC packets can recover others from it.</summary>
        public void Add(ushort sequence, ReadOnlySpan<byte> packet)
        {
            lock (_packets)
            {
                long unwrapped = Unwrap(sequence);
                if (unwrapped < 0 || (_highest >= 0 && unwrapped <= _highest - Slots))
                    return;
                if (unwrapped > _highest)
                    _highest = unwrapped;
                int slot = (int)(unwrapped % Slots);
                byte[] kept = _packets[slot];
                if (kept == null || kept.Length < packet.Length)
                {
                    if (kept != null)
                        ArrayPool<byte>.Shared.Return(kept);
                    _packets[slot] = kept = ArrayPool<byte>.Shared.Rent(Math.Max(packet.Length, 1500));
                }
                packet.CopyTo(kept);
                _lengths[slot] = packet.Length;
                _sequences[slot] = unwrapped;
            }
        }

        private bool Has(long sequence, out int slot)
        {
            slot = (int)(sequence % Slots);
            return sequence >= 0 && _sequences[slot] == sequence;
        }

        /// <summary>
        /// Recovers the source packet that a FEC packet's payload (its FEC header, level 0 header and payload) protects, writing
        /// it into the span. Returns its length, or 0 if nothing was recovered: none was missing, more than one was, or the
        /// missing one is longer than the FEC packet protects. The recovered packet is also kept.
        /// </summary>
        public int Recover(ReadOnlySpan<byte> fec, uint ssrc, Span<byte> recovered)
        {
            if (fec.Length < FecHeaderLength + 4)
                return 0;
            bool longMask = (fec[0] & 0x40) != 0;
            int maskBytes = longMask ? 6 : 2;
            int headerLength = FecHeaderLength + 2 + maskBytes;
            if (fec.Length < headerLength)
                return 0;
            ushort baseSequence = BinaryPrimitives.ReadUInt16BigEndian(fec.Slice(2));
            int protection = BinaryPrimitives.ReadUInt16BigEndian(fec.Slice(10));
            var payload = fec.Slice(headerLength, Math.Min(protection, fec.Length - headerLength));
            if (12 + payload.Length > recovered.Length)
                return 0;

            lock (_packets)
            {
                long first = Unwrap(baseSequence);
                long missing = -1;
                for (int bit = 0; bit < maskBytes * 8; bit++)
                {
                    if ((fec[12 + bit / 8] & (0x80 >> (bit % 8))) == 0)
                        continue;
                    if (!Has(first + bit, out _))
                    {
                        if (missing >= 0)
                            return 0;
                        missing = first + bit;
                    }
                }
                if (missing < 0)
                    return 0;

                // start from the FEC header's recovery fields and payload, and XOR in each kept packet it protects
                byte first0 = fec[0], first1 = fec[1];
                uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(fec.Slice(4));
                int length = BinaryPrimitives.ReadUInt16BigEndian(fec.Slice(8));
                var body = recovered.Slice(12, payload.Length);
                payload.CopyTo(body);
                for (int bit = 0; bit < maskBytes * 8; bit++)
                {
                    if ((fec[12 + bit / 8] & (0x80 >> (bit % 8))) == 0 || first + bit == missing)
                        continue;
                    Has(first + bit, out int slot);
                    var packet = new ReadOnlySpan<byte>(_packets[slot], 0, _lengths[slot]);
                    first0 ^= packet[0];
                    first1 ^= packet[1];
                    timestamp ^= BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4));
                    length ^= packet.Length - 12;
                    int covered = Math.Min(body.Length, packet.Length - 12);
                    for (int i = 0; i < covered; i++)
                        body[i] ^= packet[12 + i];
                }
                length &= 0xFFFF;
                if (length > body.Length)
                    return 0;
                recovered[0] = (byte)(0x80 | (first0 & 0x3F));
                recovered[1] = first1;
                BinaryPrimitives.WriteUInt16BigEndian(recovered.Slice(2), (ushort)missing);
                BinaryPrimitives.WriteUInt32BigEndian(recovered.Slice(4), timestamp);
                BinaryPrimitives.WriteUInt32BigEndian(recovered.Slice(8), ssrc);
                int recoveredLength = 12 + length;
                Add((ushort)missing, recovered.Slice(0, recoveredLength));
                return recoveredLength;
            }
        }

        public void Dispose()
        {
            lock (_packets)
            {
                for (int i = 0; i < Slots; i++)
                {
                    if (_packets[i] != null)
                        ArrayPool<byte>.Shared.Return(_packets[i]);
                    _packets[i] = null;
                    _sequences[i] = -1;
                }
            }
        }
    }

    /// <summary>Parses a RED packet (RFC 2198) into its blocks; redundant block headers are 4 bytes, the primary block header is 1.</summary>
    internal static class Red
    {
        /// <summary>
        /// Reads a RED payload: the primary block's payload type, offset and length, and for the last redundant block (for
        /// audio, the one carrying the previous packet) its payload type, timestamp offset, offset and length, with a length
        /// of -1 if there is none. Returns false if the payload is malformed.
        /// </summary>
        public static bool Parse(ReadOnlySpan<byte> payload, out int primaryType, out int primaryOffset, out int primaryLength,
            out int redundantType, out int redundantTimestampOffset, out int redundantOffset, out int redundantLength)
        {
            primaryType = primaryOffset = primaryLength = 0;
            redundantType = redundantTimestampOffset = redundantOffset = 0;
            redundantLength = -1;
            int at = 0;
            int data = 0;
            while (at < payload.Length && (payload[at] & 0x80) != 0)
            {
                if (at + 4 > payload.Length)
                    return false;
                redundantType = payload[at] & 0x7F;
                redundantTimestampOffset = (payload[at + 1] << 6) | (payload[at + 2] >> 2);
                redundantOffset = data;
                redundantLength = ((payload[at + 2] & 0x03) << 8) | payload[at + 3];
                data += redundantLength;
                at += 4;
            }
            if (at >= payload.Length)
                return false;
            primaryType = payload[at] & 0x7F;
            at++;
            redundantOffset += at;
            primaryOffset = at + data;
            primaryLength = payload.Length - primaryOffset;
            return primaryLength >= 0;
        }
    }
}
