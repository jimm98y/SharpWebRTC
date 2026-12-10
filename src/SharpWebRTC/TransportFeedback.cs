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
using System.Buffers.Binary;
using System.Diagnostics;

namespace SharpWebRTC
{
    /// <summary>
    /// Transport-wide congestion control feedback (draft-holmer-rmcat-transport-wide-cc-extensions-01 3.1): of each packet of
    /// the peer's of a transport-wide sequence number, whether and when it arrived, written of the arrivals recorded; and read
    /// of the peer's feedback of the packets this side sent. Of no allocation: the arrivals are kept in a ring, a feedback is
    /// written into a span of the caller's and read in place.
    /// </summary>
    internal sealed class TransportFeedback
    {
        public const int Format = 15;
        // the packets one feedback tells of at most: of 1-byte deltas, some 900 bytes
        public const int MaxPacketsPerFeedback = 400;
        // the bytes a feedback is of at most: its header, its chunks, 2 bytes of each delta, its padding
        public const int MaxLength = 20 + 2 * ((MaxPacketsPerFeedback + 6) / 7) + 2 * MaxPacketsPerFeedback + 4;
        private const int RingSize = 4096;
        private const long DeltaUnit = 250; // microseconds
        private const long ReferenceUnit = 64000; // microseconds

        // the arrivals, of the unwrapped sequence number of each slot, of microseconds of the Stopwatch: of the first packet
        // recorded, so that a connection that only sends keeps none of their 64 KB
        private readonly object _lock = new object();
        private long[] _sequences;
        private long[] _arrivals;
        private long _highest = -1;
        private long _next = -1;
        private byte _feedbackCount;
        private uint _mediaSsrc;

        public static long NowMicroseconds() => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

        /// <summary>A packet of the peer's arrived, of its transport-wide sequence number and its source.</summary>
        public void Record(ushort sequence, uint ssrc, long arrivalMicroseconds)
        {
            lock (_lock)
            {
                if (_sequences == null)
                {
                    _sequences = new long[RingSize];
                    _arrivals = new long[RingSize];
                    _sequences.AsSpan().Fill(-1);
                }
                long unwrapped = _highest < 0 ? sequence : _highest + (short)(ushort)(sequence - (ushort)_highest);
                if (unwrapped < 0)
                    return;
                if (unwrapped > _highest)
                    _highest = unwrapped;
                if (_next < 0)
                    _next = unwrapped;
                int slot = (int)(unwrapped % RingSize);
                _sequences[slot] = unwrapped;
                _arrivals[slot] = arrivalMicroseconds;
                _mediaSsrc = ssrc;
            }
        }

        /// <summary>
        /// A feedback of the arrivals since the last one, of <see cref="MaxPacketsPerFeedback"/> at most, into the span - of
        /// <see cref="MaxLength"/> bytes; 0 of none to tell of.
        /// </summary>
        public int Write(Span<byte> packet, uint senderSsrc)
        {
            Span<byte> symbols = stackalloc byte[MaxPacketsPerFeedback];
            Span<short> values = stackalloc short[MaxPacketsPerFeedback];
            lock (_lock)
            {
                if (_highest < 0 || _next > _highest)
                    return 0;
                // of a gap larger than the ring, what was before it is told of no more
                long first = Math.Max(_next, _highest - RingSize + 1);
                long last = Math.Min(_highest, first + MaxPacketsPerFeedback - 1);

                // the reference time, of the first packet received; of none received, told of with the next that is
                long reference = -1;
                for (long s = first; s <= last && reference < 0; s++)
                {
                    if (Arrival(s, out long arrival))
                        reference = arrival / ReferenceUnit;
                }
                if (reference < 0)
                    return 0;

                // of each packet its symbol and its delta; of a delta too large for 2 bytes, the feedback ends before it
                int count = 0;
                int deltaBytes = 0;
                long previous = reference * ReferenceUnit;
                for (long s = first; s <= last; s++, count++)
                {
                    if (!Arrival(s, out long arrival))
                    {
                        symbols[count] = 0;
                        continue;
                    }
                    long delta = (arrival - previous) / DeltaUnit;
                    if (delta >= 0 && delta <= 255)
                        symbols[count] = 1;
                    else if (delta >= short.MinValue && delta <= short.MaxValue)
                        symbols[count] = 2;
                    else
                        break;
                    values[count] = (short)delta;
                    previous += delta * DeltaUnit;
                    deltaBytes += symbols[count];
                }
                if (count == 0)
                    return 0;

                int chunkCount = (count + 6) / 7;
                int length = 20 + 2 * chunkCount + deltaBytes;
                int padded = (length + 3) / 4 * 4;
                packet[0] = (byte)(0x80 | Format | (padded != length ? 0x20 : 0));
                packet[1] = 205;
                BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), (ushort)(padded / 4 - 1));
                BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(4), senderSsrc);
                BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8), _mediaSsrc);
                BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(12), (ushort)first);
                BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(14), (ushort)count);
                int referenceTime = (int)(reference & 0xFFFFFF);
                packet[16] = (byte)(referenceTime >> 16);
                packet[17] = (byte)(referenceTime >> 8);
                packet[18] = (byte)referenceTime;
                packet[19] = _feedbackCount++;
                // status vector chunks, of seven 2-bit symbols each
                int at = 20;
                for (int c = 0; c < chunkCount; c++)
                {
                    int chunk = 0xC000;
                    for (int i = 0; i < 7; i++)
                    {
                        int index = c * 7 + i;
                        chunk |= (index < count ? symbols[index] : 0) << (12 - 2 * i);
                    }
                    BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(at), (ushort)chunk);
                    at += 2;
                }
                for (int i = 0; i < count; i++)
                {
                    if (symbols[i] == 1)
                    {
                        packet[at++] = (byte)values[i];
                    }
                    else if (symbols[i] == 2)
                    {
                        BinaryPrimitives.WriteInt16BigEndian(packet.Slice(at), values[i]);
                        at += 2;
                    }
                }
                // padding, its count in its last byte (RFC 3550 6.4.1)
                for (; at < padded; at++)
                    packet[at] = 0;
                if (padded != length)
                    packet[padded - 1] = (byte)(padded - length);
                _next = first + count;
                return padded;
            }
        }

        private bool Arrival(long sequence, out long arrival)
        {
            int slot = (int)(sequence % RingSize);
            arrival = _arrivals[slot];
            return _sequences[slot] == sequence;
        }

        /// <summary>The packets a feedback tells of, of the RTCP packet whole, in the order of their sequence numbers; false of one malformed.</summary>
        public static bool Read(ReadOnlySpan<byte> packet, IFeedbackReceiver receiver)
        {
            if (packet.Length < 20 || (packet[0] & 0x1F) != Format || packet[1] != 205)
                return false;
            int end = packet.Length;
            if ((packet[0] & 0x20) != 0)
                end -= packet[packet.Length - 1];
            ushort baseSequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12));
            int count = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(14));
            // of the peer's clock of 64 ms, of 24 bits: wrapped each 12.4 days, of whatever its clock began of - read as it is,
            //  not of a sign, of the receiver to unwrap (BandwidthEstimator)
            int referenceTime = (packet[16] << 16) | (packet[17] << 8) | packet[18];
            if (count == 0)
                return false;

            // the deltas begin after the chunks: the chunks gone over twice, rather than their symbols kept
            int at = 20;
            for (int read = 0; read < count; read += Symbols(BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at - 2))))
            {
                if (at + 2 > end)
                    return false;
                at += 2;
            }
            int deltas = at;

            long time = referenceTime * ReferenceUnit;
            receiver.BeginFeedback();
            at = 20;
            for (int read = 0; read < count; )
            {
                int chunk = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at));
                at += 2;
                int symbols = Math.Min(Symbols(chunk), count - read);
                for (int i = 0; i < symbols; i++, read++)
                {
                    ushort sequence = unchecked((ushort)(baseSequence + read));
                    int symbol = Symbol(chunk, i);
                    if (symbol == 1 && deltas + 1 <= end)
                    {
                        time += packet[deltas++] * DeltaUnit;
                        receiver.Received(sequence, time);
                    }
                    else if (symbol == 2 && deltas + 2 <= end)
                    {
                        time += BinaryPrimitives.ReadInt16BigEndian(packet.Slice(deltas)) * DeltaUnit;
                        deltas += 2;
                        receiver.Received(sequence, time);
                    }
                    else
                    {
                        receiver.Lost(sequence);
                    }
                }
            }
            receiver.EndFeedback();
            return true;
        }

        // of a packet status chunk: the symbols it is of - a run of 13 bits of length, 14 of 1 bit, or 7 of 2 - and each
        private static int Symbols(int chunk) => (chunk & 0x8000) == 0 ? chunk & 0x1FFF : (chunk & 0x4000) == 0 ? 14 : 7;

        private static int Symbol(int chunk, int index)
            => (chunk & 0x8000) == 0 ? (chunk >> 13) & 0x03 : (chunk & 0x4000) == 0 ? (chunk >> (13 - index)) & 0x01 : (chunk >> (12 - 2 * index)) & 0x03;
    }

    /// <summary>What a feedback tells of, packet by packet, in the order of their sequence numbers.</summary>
    internal interface IFeedbackReceiver
    {
        void BeginFeedback();
        void Received(ushort sequence, long arrivalMicroseconds);
        void Lost(ushort sequence);
        void EndFeedback();
    }
}
