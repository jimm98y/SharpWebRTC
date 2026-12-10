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
    /// The source of a sending track: its SSRC, its sequence numbers - starting from a random one (RFC 3550 section 5.1) -
    /// what a sender report says about it, and the packets it sent last, as SRTP protected them, to resend on a NACK
    /// (RFC 4585 section 6.2.1). Its packets are numbered and protected in order under its lock.
    /// </summary>
    internal sealed class RtpSender
    {
        // a packet is resent at most once in this interval: when NACKs ask for it again and again, only the first is answered
        private static readonly long RetransmitInterval = Stopwatch.Frequency / 4;

        private readonly byte[][] _history;
        private readonly int[] _lengths;
        private readonly ushort[] _sequences;
        private readonly long[] _retransmitted;
        // for each kept packet, whether it is kept as SRTP protected it (resent as it went) or as it was before, for RTX
        private readonly bool[] _protected;
        private readonly int _budgetPerSecond;
        private double _budget;
        private long _budgetAt;

        // as in libwebrtc's history: a packet is kept for max(1 s, 3 RTT) - a later NACK is for a frame the peer has given up
        // on - and its buffer is then freed for the next packet, so a sender keeps only its busiest second, not the 768 KB of
        // 512 full slots. The buffers are kept, not left to the GC: when each lived a second, a key frame's burst of them died
        // in every gen1 collection. But not forever: each period, as many as were never taken during it - the lowest free
        // count in it - are released, so once the history shrinks (the RTT has fallen, the bursts are over) the free buffers
        // match its recent need, not its peak - with 400 viewers and an RTT of seconds, each sender held on to 1.5 MB.
        private readonly long[] _storedAt;
        private readonly long _keepFor;
        private int _evict;
        private readonly byte[][] _free;
        private int _freeCount;
        // free buffers unused for this long are released: with 5 s, the stream's bitrate over the following seconds was
        //  allocated again - with 1000 viewers 4 MB/s, living past the young generation, a gen1 of 700 MB of garbage
        private readonly long _trimEvery;
        private long _trimmedAt;
        private int _freeLow;
        // for an RTX packet, only its payload is kept - in its slot's buffer, or in one many senders share - along with its
        //  marker, payload type and timestamp: RTX resends nothing else of it; allocated with the first such packet
        private (byte MarkerAndType, uint Timestamp, ReadOnlyMemory<byte> Payload, SharedPayload Owner)[] _shared;
        // the thread's last payloads: when a server sends a stream's packet to each of its viewers in turn, the second viewer
        //  makes a copy that all the others keep - with 1000 viewers, 2 copies rather than 1000 - matched byte for byte, after
        //  comparing the length and a fingerprint of the bytes with the last payload that was not shared, so a stream with one
        //  viewer makes no copy. The copy comes from a pool, is reference-counted by the thread and by every slot that keeps
        //  it, and goes back to the pool when the last one releases it: otherwise, for a camera with many viewers, a copy of
        //  each of its packets was made and dropped
        [ThreadStatic] private static SharedPayload t_shared;
        [ThreadStatic] private static int t_length;
        [ThreadStatic] private static ulong t_print;
        // the header of a packet whose payload alone is kept, rebuilt when it is retransmitted; guarded by the sender's lock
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

        // the free buffers available to take, for the tests
        internal int FreeBuffers => _freeCount;

        public ushort NextSequence { get; set; }

        /// <summary>The SSRC of its RTX retransmissions (RFC 4588), which have their own sequence numbers.</summary>
        public uint RtxSsrc { get; }

        public ushort NextRtxSequence { get; set; }

        public uint PacketCount { get; private set; }

        public uint OctetCount { get; private set; }

        public bool HasSent => PacketCount > 0;

        // for the stats: the retransmissions sent, and the NACKs, PLIs and FIRs received; updated with Interlocked, not under PeerConnection's _sync
        public long Retransmitted, NacksReceived, Plis, Firs;

        // the peer's last report about it, and the round trip computed from it; guarded by its lock
        public SharpRTCP.ReportBlock RemoteReport;
        public TimeSpan? RoundTripTime;

        private uint _lastTimestamp;
        private long _lastSentAt;
        private int _clockRate;

        /// <summary>Records a sent packet, given its timestamp, its payload's length, and its format's clock rate.</summary>
        public void Sent(uint timestamp, int payloadLength, int clockRate)
        {
            PacketCount++;
            OctetCount += (uint)payloadLength;
            _lastTimestamp = timestamp;
            _lastSentAt = Stopwatch.GetTimestamp();
            _clockRate = clockRate;
        }

        /// <summary>The current RTP timestamp, as a sender report gives it: the last one sent, advanced by the time since at its clock rate.</summary>
        public uint TimestampNow()
        {
            long elapsed = Stopwatch.GetTimestamp() - _lastSentAt;
            return unchecked(_lastTimestamp + (uint)(elapsed * (double)_clockRate / Stopwatch.Frequency));
        }

        /// <summary>
        /// Keeps a packet as it was sent, in the slot for its sequence number, in a buffer each slot keeps: as SRTP protected
        /// it, or as it was before protection, to be resent over RTX.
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
        /// Keeps a packet for RTX, as it was sent, reduced to what RTX resends: its marker, payload type and timestamp, and its
        /// payload - in a copy of the same bytes that other senders on the thread kept, otherwise in its slot's buffer.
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

        // a buffer to keep a packet in: one of the sender's free buffers, else one from the process's stock, else a new one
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

        // releases a slot's shared payload copy: the last holder returns the copy to its pool
        private void LetGoOfShared(int slot)
        {
            if (_shared == null)
                return;
            _shared[slot].Owner?.Release();
            _shared[slot] = default;
        }

        private bool IsKept(int slot) => _history[slot] != null || (_shared != null && !_shared[slot].Payload.IsEmpty);

        // after a packet is kept in the slot: releases what has been kept longer than the limit, and trims the free buffers
        private void Kept(ushort sequence, int slot, long now)
        {
            _sequences[slot] = sequence;
            _retransmitted[slot] = 0;
            _storedAt[slot] = now;

            // from the oldest onward, release what has been kept too long: packets fill the slots in the order they were sent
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
                // to the process's stock, not the GC: for the next peak of this sender or another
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
        /// Gets the packet with this sequence number to resend on a NACK, as it is kept - to be copied under the lock. False if it
        /// is no longer kept, was resent recently (within a quarter of a second), or is over the per-second retransmission
        /// budget - otherwise a peer asking for more than a lossy path would could turn a NACK of a few bytes into many times
        /// as much traffic.
        /// </summary>
        public bool TryRetransmit(ushort sequence, out byte[] packet, out int length, out bool isProtected, out ReadOnlyMemory<byte> payload)
            => TryTake(sequence, false, out packet, out length, out isProtected, out payload);

        /// <summary>
        /// Gets the packet with this sequence number to resend over RTX as a probe of the path: like <see cref="TryRetransmit"/>,
        /// but with no budget or interval - nothing asked for it, and the peer drops it as a packet it already has.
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
                // only the payload is kept: rebuild its header without extensions - RTX resends none of the original's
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

        /// <summary>Gets the packet with this sequence number as it was sent; false if it is no longer kept.</summary>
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
    /// A payload that many senders keep for RTX - from a stream sent to each of its viewers in turn - taken from a pool:
    /// reference-counted by each holder, and returned to the pool when the last one releases it. Each holder uses it under
    /// its sender's lock; it has no lock of its own besides the pool's.
    /// </summary>
    internal sealed class SharedPayload
    {
        // the most spare copies kept, out of those used for every stream's last second of packets: beyond this, left to the GC
        private const int MostSpare = 4096;

        private static readonly Stack<SharedPayload> Spare = new Stack<SharedPayload>(MostSpare);

        private byte[] _buffer;
        private int _length;
        private int _references;

        public ReadOnlySpan<byte> Span => new ReadOnlySpan<byte>(_buffer, 0, _length);

        public ReadOnlyMemory<byte> Memory => new ReadOnlyMemory<byte>(_buffer, 0, _length);

        /// <summary>Copies the payload, with one reference, held by the caller.</summary>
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

        /// <summary>Releases a reference; releasing the last one returns the copy to the pool.</summary>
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

        // for the tests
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
