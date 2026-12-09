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
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace SharpWebRTC
{
    /// <summary>
    /// The source of a track that sends: its SSRC, its sequence numbers - from a random first (RFC 3550 5.1) - what a sender
    /// report says of it, and the packets it sent last, as SRTP protected them, to send again of a NACK (RFC 4585 6.2.1). Its
    /// lock is the one of the order its packets are numbered and protected in.
    /// </summary>
    internal sealed class RtpSender
    {
        // a packet sent again at most once of this long: of a NACK that asks of it again and again, the first alone answered
        private static readonly long RetransmitInterval = Stopwatch.Frequency / 4;

        private readonly byte[][] _history;
        private readonly int[] _lengths;
        private readonly ushort[] _sequences;
        private readonly long[] _retransmitted;
        // of each packet kept, whether it is kept as SRTP protected it - sent again as it went - or as it was before, of RTX
        private readonly bool[] _protected;
        private readonly int _budgetPerSecond;
        private double _budget;
        private long _budgetAt;

        // as libwebrtc's history: a packet kept of max(1 s, 3 RTT) - a NACK of later is of a frame the peer gave up - its buffer
        // then let go to the next packet's, so that what a sender keeps is of its busiest second, not the 768 KB of 512 slots
        // full. Kept, not left to the GC: of buffers of a second each, a key frame's burst of them died of each gen1 collection.
        // But not kept for ever: of each period, as many as were never taken in it - the fewest free of it - are let go, so of a
        // history shrunk (of an RTT fallen, of bursts past) the free are of its recent need, not of its peak - of 400 viewers of
        // an RTT of seconds, 1.5 MB of each sender held on.
        private readonly long[] _storedAt;
        private readonly long _keepFor;
        private int _evict;
        private readonly byte[][] _free;
        private int _freeCount;
        // of the buffers free none used of so long let go: of 5 s, of a stream's bitrate of the seconds after, of 1000 viewers
        //  4 MB/s made again, living past the young generation, of a gen1 of 700 MB garbage
        private readonly long _trimEvery;
        private long _trimmedAt;
        private int _freeLow;
        // of a packet of RTX, its payload alone kept - of a buffer of its slot, or of one many senders share - its marker and
        //  payload type and its timestamp: RTX sends nothing else of it again; of the first such packet
        private (byte MarkerAndType, uint Timestamp, ReadOnlyMemory<byte> Payload, SharedPayload Owner)[] _shared;
        // of the thread's last payloads: of a server sending a packet of a stream to each of its viewers in turn, the second of
        //  them makes a copy of it all the others keep - of 1000 viewers, 2 copies rather than 1000 - matched byte of byte, of
        //  the length and a print of the bytes of the last of no copy shared, that a stream of one viewer makes none. The copy
        //  is of a pool, counted of the thread and of every slot that keeps it, and back to it of the last let go: of a camera of
        //  many viewers, a copy of each of its packets was made and dropped
        [ThreadStatic] private static SharedPayload t_shared;
        [ThreadStatic] private static int t_length;
        [ThreadStatic] private static ulong t_print;
        // the header of a packet of a payload kept, rebuilt of its retransmission: of the sender's lock
        private readonly byte[] _header = new byte[12];

        public RtpSender(uint ssrc, ushort firstSequence, int history, int retransmissionsPerSecond = 200, uint rtxSsrc = 0, ushort firstRtxSequence = 0, double keepSeconds = 1, double trimSeconds = 30)
        {
            Ssrc = ssrc;
            NextSequence = firstSequence;
            RtxSsrc = rtxSsrc;
            NextRtxSequence = firstRtxSequence;
            _protected = new bool[Math.Max(0, history)];
            _history = new byte[Math.Max(0, history)][];
            _lengths = new int[_history.Length];
            _sequences = new ushort[_history.Length];
            _retransmitted = new long[_history.Length];
            _storedAt = new long[_history.Length];
            _free = new byte[_history.Length][];
            _keepFor = (long)(keepSeconds * Stopwatch.Frequency);
            _trimEvery = (long)(trimSeconds * Stopwatch.Frequency);
            _trimmedAt = Stopwatch.GetTimestamp();
            _budgetPerSecond = Math.Max(0, retransmissionsPerSecond);
            _budget = _budgetPerSecond;
            _budgetAt = Stopwatch.GetTimestamp();
        }

        public uint Ssrc { get; }

        // the buffers free to take, of the tests
        internal int FreeBuffers => _freeCount;

        public ushort NextSequence { get; set; }

        /// <summary>The source of its retransmissions of RTX (RFC 4588), of their own sequence numbers.</summary>
        public uint RtxSsrc { get; }

        public ushort NextRtxSequence { get; set; }

        public uint PacketCount { get; private set; }

        public uint OctetCount { get; private set; }

        public bool HasSent => PacketCount > 0;

        // of the stats: the retransmissions sent, the NACKs, PLIs and FIRs received; of _sync's Interlocked
        public long Retransmitted, NacksReceived, Plis, Firs;

        // of the peer's last report of it, and the round trip of it; of its lock
        public SharpRTCP.ReportBlock RemoteReport;
        public TimeSpan? RoundTripTime;

        private uint _lastTimestamp;
        private long _lastSentAt;
        private int _clockRate;

        /// <summary>A packet sent: of its timestamp, its payload's length, and the clock of its format.</summary>
        public void Sent(uint timestamp, int payloadLength, int clockRate)
        {
            PacketCount++;
            OctetCount += (uint)payloadLength;
            _lastTimestamp = timestamp;
            _lastSentAt = Stopwatch.GetTimestamp();
            _clockRate = clockRate;
        }

        /// <summary>The RTP timestamp of now, as a sender report says it: the last one sent, of the time since it, of its clock.</summary>
        public uint TimestampNow()
        {
            long elapsed = Stopwatch.GetTimestamp() - _lastSentAt;
            return unchecked(_lastTimestamp + (uint)(elapsed * (double)_clockRate / Stopwatch.Frequency));
        }

        /// <summary>
        /// A packet as it went: kept in the slot of its sequence number, of a buffer each slot keeps; as SRTP protected it, or
        /// as it was before, to be sent again of RTX.
        /// </summary>
        public void Remember(ushort sequence, byte[] packet, int length, bool isProtected = true, int offset = 0)
        {
            if (_history.Length == 0)
                return;
            int slot = sequence % _history.Length;
            long now = Stopwatch.GetTimestamp();
            byte[] kept = _history[slot];
            if (kept == null || kept.Length < length)
            {
                kept = TakeBuffer(length);
                _history[slot] = kept;
            }
            Buffer.BlockCopy(packet, offset, kept, 0, length);
            _lengths[slot] = length;
            _protected[slot] = isProtected;
            LetGoOfShared(slot);
            Kept(sequence, slot, now);
        }

        /// <summary>
        /// A packet of RTX as it went, of what RTX sends again of it: its marker, payload type and timestamp, and its payload - of
        /// a copy other senders of the thread kept of the same bytes, else of a buffer of its slot.
        /// </summary>
        public void Remember(ushort sequence, byte markerAndType, uint timestamp, ReadOnlySpan<byte> payload)
        {
            if (_history.Length == 0)
                return;
            int slot = sequence % _history.Length;
            long now = Stopwatch.GetTimestamp();
            _shared ??= new (byte, uint, ReadOnlyMemory<byte>, SharedPayload)[_history.Length];
            ulong print = payload.Length < 8 ? 0 : MemoryMarshal.Read<ulong>(payload) ^ MemoryMarshal.Read<ulong>(payload.Slice(payload.Length / 2 - 4)) * 31 ^ MemoryMarshal.Read<ulong>(payload.Slice(payload.Length - 8)) * 961;
            SharedPayload shared = t_shared;
            if (shared == null || !payload.SequenceEqual(shared.Span))
            {
                shared = null;
                if (payload.Length >= 8 && payload.Length == t_length && print == t_print)
                {
                    t_shared?.Release();
                    t_shared = shared = SharedPayload.Copy(payload);
                }
                t_length = payload.Length;
                t_print = print;
            }
            LetGoOfShared(slot);
            ReadOnlyMemory<byte> kept;
            if (shared != null)
            {
                byte[] old = _history[slot];
                if (old != null)
                {
                    _history[slot] = null;
                    if (_freeCount < _free.Length)
                        _free[_freeCount++] = old;
                }
                shared.AddReference();
                kept = shared.Memory;
            }
            else
            {
                byte[] own = _history[slot];
                if (own == null || own.Length < payload.Length)
                {
                    own = TakeBuffer(payload.Length);
                    _history[slot] = own;
                }
                payload.CopyTo(own);
                kept = new ReadOnlyMemory<byte>(own, 0, payload.Length);
            }
            _shared[slot] = (markerAndType, timestamp, kept, shared);
            _lengths[slot] = _header.Length + payload.Length;
            _protected[slot] = false;
            Kept(sequence, slot, now);
        }

        // a buffer of a packet to keep: of the sender's free, else of the process's stock, else new
        private byte[] TakeBuffer(int length)
        {
            if (_freeCount > 0 && _free[_freeCount - 1].Length >= length)
            {
                byte[] free = _free[--_freeCount];
                _free[_freeCount] = null;
                if (_freeCount < _freeLow)
                    _freeLow = _freeCount;
                return free;
            }
            return length <= BufferStock.History.Length ? BufferStock.History.Take() : new byte[length];
        }

        // a slot's payload of a copy shared let go of: the copy back to its pool of the last that kept it
        private void LetGoOfShared(int slot)
        {
            if (_shared == null)
                return;
            _shared[slot].Owner?.Release();
            _shared[slot] = default;
        }

        private bool IsKept(int slot) => _history[slot] != null || (_shared != null && !_shared[slot].Payload.IsEmpty);

        // of a packet kept in the slot: what is kept of longer than it is to be let go, the free buffers trimmed
        private void Kept(ushort sequence, int slot, long now)
        {
            _sequences[slot] = sequence;
            _retransmitted[slot] = 0;
            _storedAt[slot] = now;

            // of the oldest on, what is kept of longer than it is to be: the packets are of the slots in the order they went
            long keepFor = Math.Max(_keepFor, (long)(3 * (RoundTripTime?.TotalSeconds ?? 0) * Stopwatch.Frequency));
            if (_evict == slot)
                _evict = (slot + 1) % _history.Length;
            for (int i = 0; i < _history.Length && _evict != slot; i++, _evict = (_evict + 1) % _history.Length)
            {
                if (!IsKept(_evict))
                    continue;
                if (now - _storedAt[_evict] <= keepFor)
                    break;
                byte[] old = _history[_evict];
                _history[_evict] = null;
                LetGoOfShared(_evict);
                if (old != null && _freeCount < _free.Length)
                    _free[_freeCount++] = old;
            }

            if (now - _trimmedAt >= _trimEvery)
            {
                // to the process's stock, not the GC: of the next peak of this sender or another's
                for (int i = Math.Min(_freeLow, _freeCount); i > 0; i--)
                {
                    BufferStock.History.Give(_free[--_freeCount]);
                    _free[_freeCount] = null;
                }
                _freeLow = _freeCount;
                _trimmedAt = now;
            }
        }

        /// <summary>
        /// The packet of the sequence number to send again of a NACK, as it is kept - to be copied under the lock: false of one no longer kept,
        /// sent again of late (a quarter of a second), or past the budget of retransmissions of each second - of a peer that
        /// asks more than a lossy path does, what a NACK of a few bytes would make many times as many sent.
        /// </summary>
        public bool TryRetransmit(ushort sequence, out byte[] packet, out int length, out bool isProtected, out ReadOnlyMemory<byte> payload)
            => TryTake(sequence, false, out packet, out length, out isProtected, out payload);

        /// <summary>
        /// The packet of the sequence number to send again as a probe of the path, of RTX: as <see cref="TryRetransmit"/>, of
        /// no budget nor interval - nothing asked for it, and the peer drops it as a packet it has.
        /// </summary>
        public bool TryProbe(ushort sequence, out byte[] packet, out int length, out bool isProtected, out ReadOnlyMemory<byte> payload)
            => TryTake(sequence, true, out packet, out length, out isProtected, out payload);

        private bool TryTake(ushort sequence, bool probe, out byte[] packet, out int length, out bool isProtected, out ReadOnlyMemory<byte> payload)
        {
            packet = null;
            length = 0;
            isProtected = true;
            payload = default;
            if (_history.Length == 0)
                return false;
            int slot = sequence % _history.Length;
            if (!IsKept(slot) || _sequences[slot] != sequence)
                return false;
            if (!probe)
            {
                long now = Stopwatch.GetTimestamp();
                if (_retransmitted[slot] != 0 && now - _retransmitted[slot] < RetransmitInterval)
                    return false;
                _budget = Math.Min(_budgetPerSecond, _budget + (now - _budgetAt) * (double)_budgetPerSecond / Stopwatch.Frequency);
                _budgetAt = now;
                if (_budget < 1)
                    return false;
                _budget--;
                _retransmitted[slot] = now;
            }
            packet = _history[slot];
            length = _lengths[slot];
            isProtected = _protected[slot];
            if (_shared != null && !_shared[slot].Payload.IsEmpty)
            {
                // of a payload kept: its header rebuilt, of no extensions - RTX sends none of the original's again
                var shared = _shared[slot];
                _header[0] = 0x80;
                _header[1] = shared.MarkerAndType;
                BinaryPrimitives.WriteUInt32BigEndian(_header.AsSpan(4), shared.Timestamp);
                packet = _header;
                length = _header.Length;
                payload = shared.Payload;
            }
            return true;
        }

        /// <summary>The packet of the sequence number as it was sent; false of one no longer kept.</summary>
        public bool TryGet(ushort sequence, out byte[] packet, out int length)
        {
            packet = null;
            length = 0;
            if (_history.Length == 0)
                return false;
            int slot = sequence % _history.Length;
            if (_history[slot] == null || _sequences[slot] != sequence)
                return false;
            packet = _history[slot];
            length = _lengths[slot];
            return true;
        }
    }

    /// <summary>
    /// A payload many senders keep of RTX - of a stream sent to each of its viewers in turn - of a pool: counted of each that
    /// keeps it, and back to the pool of the last let go. Of the senders' locks each, of no lock of its own but the pool's.
    /// </summary>
    internal sealed class SharedPayload
    {
        // of the copies of every stream's last second of packets in use, the spare kept: past these, let go to the GC
        private const int MostSpare = 4096;

        private static readonly Stack<SharedPayload> Spare = new Stack<SharedPayload>(MostSpare);

        private byte[] _buffer;
        private int _length;
        private int _references;

        public ReadOnlySpan<byte> Span => new ReadOnlySpan<byte>(_buffer, 0, _length);

        public ReadOnlyMemory<byte> Memory => new ReadOnlyMemory<byte>(_buffer, 0, _length);

        /// <summary>A copy of the payload, of one reference: of its maker.</summary>
        public static SharedPayload Copy(ReadOnlySpan<byte> payload)
        {
            SharedPayload copy = null;
            lock (Spare)
            {
                if (Spare.Count > 0)
                    copy = Spare.Pop();
            }
            copy ??= new SharedPayload();
            if (copy._buffer == null || copy._buffer.Length < payload.Length)
            {
                BufferStock.History.Give(copy._buffer);
                copy._buffer = payload.Length <= BufferStock.History.Length ? BufferStock.History.Take() : new byte[payload.Length];
            }
            payload.CopyTo(copy._buffer);
            copy._length = payload.Length;
            copy._references = 1;
            return copy;
        }

        public void AddReference() => Interlocked.Increment(ref _references);

        /// <summary>A reference let go of: of the last, the copy back to the pool.</summary>
        public void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0)
                return;
            lock (Spare)
            {
                if (Spare.Count < MostSpare)
                    Spare.Push(this);
            }
        }

        // of the tests
        internal static int SpareCount
        {
            get
            {
                lock (Spare)
                    return Spare.Count;
            }
        }
    }
}
