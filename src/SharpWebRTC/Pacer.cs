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
using System.Collections.Generic;
using System.Threading;

namespace SharpWebRTC
{
    /// <summary>
    /// The packets of video sent at a rate - of GCC, 2.5 times the estimate (draft-ietf-rmcat-gcc-02 4) - rather than a frame
    /// of them at once, which would build a queue on the path the estimate is to see. Of a queue empty and a budget left, a
    /// packet goes at once; else in its order, of one of the few threads all the pacers share (<see cref="PacerThread"/>):
    /// of a thread each, a server of 200 viewers had 200 threads to wait on. Each packet the pacer is given is its own, of the
    /// array pool, returned once sent; of a queue full, what comes goes at once, as a sender too fast for the rate is not to
    /// be held back of seconds. Of no allocation: the queue is a ring of the buffers given.
    /// </summary>
    internal sealed class Pacer : IDisposable
    {
        private const int MaxQueued = 2048;
        // of audio: a second of 20 ms packets, and more
        private const int MaxFirst = 64;
        // the budget a pause of the thread may let build: of a timer of 15 ms, a burst of 40 ms at most
        private const double MaxBudgetSeconds = 0.040;
        // no packet queued longer than this (libwebrtc's pacer's 2 s): of a queue the rate would not send in time, the rate
        //  that sends it by the deadline of its oldest packet - a queue holds some 2 s of the bitrate at most, not its 2048
        //  packets, of an estimate fallen low 2.4 MB of each viewer
        private const double MaxQueueSeconds = 2.0;

        // the buffers of its packets, of no lock: rented of the threads that send, returned of its own. Of ArrayPool<byte>.Shared
        //  alone, of a stream of 1000 viewers more were queued than its caches of each core hold, and most were new arrays.
        //  As many as a key frame's burst queues; of each 5 s, those never taken in it (the fewest spare of it) let go.
        private const int BufferSize = 2048, MaxSpare = 128;
        private readonly byte[][] _spare = new byte[MaxSpare][];
        private int _spareCount, _spareLow;
        private long _trimmedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        private readonly Func<byte[], int, bool> _send;
        // of the packets of one length queued, sent of one call (a buffer, its length, the length of each): of a send of each,
        //  of the system's call each, most of what the pacers' threads did - of no system of segmentation, of a send of each
        private readonly Func<byte[], int, int, bool> _sendSegments;
        private const int MaxBatch = 32, MaxBatchBytes = 60000;
        // of its thread's alone, of Drain: the packets taken after the first, and the buffer of a batch, of each thread
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _batch = new (byte[], int, int)[MaxBatch - 1];
        [ThreadStatic] private static byte[] t_batchBuffer;
        private readonly Action<int, int> _sent;
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _queue = new (byte[], int, int)[MaxQueued];
        private int _head, _count;
        // the audio, sent before the video queued and of no budget to wait for (as libwebrtc's pacer has it): of the thread's
        //  rather than the sender's, so of a stream of many viewers its sends are of the pacers' threads, not of one
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _first = new (byte[], int, int)[MaxFirst];
        private int _firstHead, _firstCount;
        private double _budget;
        private long _budgetAt;
        private long _rate;
        // the bits of _queue, when each of its packets was queued, and the rate of the budget last refilled: the estimate's,
        //  or of a queue to send by its oldest's deadline more
        private long _queuedBits;
        private readonly long[] _queuedAt = new long[MaxQueued];
        private long _effectiveRate = 1;
        // of a floor of the rate the video comes at (of more than 0): the factor of it, and the rate of the last two half
        //  seconds - of a camera forwarded, of no encoder to follow the estimate, the estimate's rate below it only delayed it
        private readonly double _sourceFactor;
        private long _sourceBits, _sourceAt = System.Diagnostics.Stopwatch.GetTimestamp(), _sourceRate, _lastSourceRate;
        private bool _closed;
        private readonly PacerThread _thread;
        // of _queue held: whether its thread has it to drain
        private bool _scheduled;
        // of its thread's alone: whether it is of the pacers the thread drains
        internal bool Listed;
        // of its thread's alone: when it is next to be drained, of Stopwatch ticks - of 0, at once
        internal long DueAt;

        /// <param name="send">Sends a packet: of its buffer and length.</param>
        /// <param name="sent">Of a packet sent: its transport-wide sequence number - of -1 of none - and its length.</param>
        /// <param name="sourceFactor">Of more than 0, the least rate: of this many times the rate the video comes at.</param>
        /// <param name="sendSegments">Of more than one packet of one length queued: sends them of one call - a buffer of them back to
        /// back, its length, and the length of each. Of null, a send of each.</param>
        public Pacer(Func<byte[], int, bool> send, Action<int, int> sent, long rate, double sourceFactor = 0, Func<byte[], int, int, bool> sendSegments = null)
        {
            _send = send;
            _sendSegments = sendSegments;
            _sent = sent;
            _rate = rate;
            _sourceFactor = sourceFactor;
            _budgetAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _thread = PacerThread.Next();
        }

        /// <summary>The rate of bits each second the packets go at.</summary>
        public long Rate
        {
            get { lock (_queue) return _rate; }
            set { lock (_queue) _rate = Math.Max(1, value); }
        }

        /// <summary>The packets waiting.</summary>
        public int Queued { get { lock (_queue) return _count; } }

        /// <summary>A packet of a buffer of the array pool, the pacer's now: sent at once, or once its turn comes.</summary>
        public bool Send(byte[] buffer, int length, int transportSequence)
        {
            bool wake = false;
            lock (_queue)
            {
                if (_sourceFactor > 0)
                {
                    _sourceBits += length * 8;
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (now - _sourceAt >= System.Diagnostics.Stopwatch.Frequency / 2)
                    {
                        _lastSourceRate = _sourceRate;
                        _sourceRate = _sourceBits * System.Diagnostics.Stopwatch.Frequency / (now - _sourceAt);
                        _sourceBits = 0;
                        _sourceAt = now;
                    }
                }
                if (!_closed && (_count > 0 || _firstCount > 0 || Refill() <= 0) && _count < MaxQueued)
                {
                    _queue[(_head + _count) % MaxQueued] = (buffer, length, transportSequence);
                    _queuedAt[(_head + _count) % MaxQueued] = System.Diagnostics.Stopwatch.GetTimestamp();
                    _count++;
                    _queuedBits += length * 8;
                    // of a queue its thread does not have yet: to it
                    if (!_scheduled)
                        wake = _scheduled = true;
                    buffer = null;
                }
                else
                    _budget -= length * 8;
            }
            if (buffer != null)
                return Transmit(buffer, length, transportSequence);
            if (wake)
                _thread.Add(this);
            return true;
        }

        /// <summary>
        /// Of a packet of audio: sent of the pacer's thread, before any video queued, of no budget to wait for - its length
        /// is of the budget still. Of the pacer closed, or of its audio full, at once.
        /// </summary>
        public bool SendFirst(byte[] buffer, int length, int transportSequence)
        {
            bool wake = false;
            lock (_queue)
            {
                if (!_closed && _firstCount < MaxFirst)
                {
                    _first[(_firstHead + _firstCount) % MaxFirst] = (buffer, length, transportSequence);
                    _firstCount++;
                    if (!_scheduled)
                        wake = _scheduled = true;
                    buffer = null;
                }
                else
                    _budget -= length * 8;
            }
            if (buffer != null)
                return Transmit(buffer, length, transportSequence);
            if (wake)
                _thread.Add(this);
            return true;
        }

        /// <summary>A buffer of a packet to be sent of it, of its own spare ones first.</summary>
        public byte[] Rent(int length)
        {
            if (length > BufferSize)
                return ArrayPool<byte>.Shared.Rent(length);
            for (int i = 0; i < MaxSpare; i++)
            {
                if (Volatile.Read(ref _spare[i]) != null)
                {
                    byte[] spare = Interlocked.Exchange(ref _spare[i], null);
                    if (spare != null)
                    {
                        int count = Interlocked.Decrement(ref _spareCount);
                        if (count < _spareLow)
                            _spareLow = count;
                        return spare;
                    }
                }
            }
            return ArrayPool<byte>.Shared.Rent(BufferSize);
        }

        /// <summary>A buffer back, to its spare ones while there is room.</summary>
        public void Return(byte[] buffer)
        {
            if (buffer.Length == BufferSize)
            {
                for (int i = 0; i < MaxSpare; i++)
                {
                    if (Volatile.Read(ref _spare[i]) == null && Interlocked.CompareExchange(ref _spare[i], buffer, null) == null)
                    {
                        Interlocked.Increment(ref _spareCount);
                        buffer = null;
                        break;
                    }
                }
            }
            if (buffer != null)
                ArrayPool<byte>.Shared.Return(buffer);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _trimmedAt >= 5 * System.Diagnostics.Stopwatch.Frequency)
            {
                _trimmedAt = now;
                for (int i = MaxSpare - 1, trim = _spareLow; i >= 0 && trim > 0; i--)
                {
                    byte[] spare = Interlocked.Exchange(ref _spare[i], null);
                    if (spare != null)
                    {
                        trim--;
                        Interlocked.Decrement(ref _spareCount);
                        ArrayPool<byte>.Shared.Return(spare);
                    }
                }
                _spareLow = Volatile.Read(ref _spareCount);
            }
        }

        private bool Transmit(byte[] buffer, int length, int transportSequence)
        {
            try
            {
                bool sent = _send(buffer, length);
                _sent(transportSequence, length);
                return sent;
            }
            finally
            {
                Return(buffer);
            }
        }

        // the budget of the time since it was last refilled, of bits; of _queue held
        private double Refill()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double seconds = (now - _budgetAt) / (double)System.Diagnostics.Stopwatch.Frequency;
            _budgetAt = now;
            _effectiveRate = Math.Max(_rate, (long)(Math.Max(_sourceRate, _lastSourceRate) * _sourceFactor));
            if (_count > 0)
            {
                double left = Math.Max(0.010, MaxQueueSeconds - (now - _queuedAt[_head]) / (double)System.Diagnostics.Stopwatch.Frequency);
                _effectiveRate = Math.Max(_effectiveRate, (long)(_queuedBits / left));
            }
            _budget = Math.Min(_effectiveRate * MaxBudgetSeconds, _budget + _effectiveRate * seconds);
            return _budget;
        }

        /// <summary>
        /// Of its thread: of the queue, what the budget lets go, sent; the milliseconds to wait for the budget of the next - 1
        /// to 5 - or -1 of a queue empty, or of the pacer closed, which its thread then has no more.
        /// </summary>
        internal int Drain()
        {
            while (true)
            {
                (byte[] Buffer, int Length, int TransportSequence) item;
                int batched = 0;
                lock (_queue)
                {
                    if (_closed || (_count == 0 && _firstCount == 0))
                    {
                        _scheduled = false;
                        return -1;
                    }
                    if (_firstCount > 0)
                    {
                        Refill();
                        item = _first[_firstHead];
                        _first[_firstHead] = default;
                        _firstHead = (_firstHead + 1) % MaxFirst;
                        _firstCount--;
                    }
                    else
                    {
                        if (Refill() <= 0)
                            return Math.Max(1, Math.Min(5, (int)(-_budget * 1000 / _effectiveRate)));
                        item = _queue[_head];
                        _queue[_head] = default;
                        _head = (_head + 1) % MaxQueued;
                        _count--;
                        _queuedBits -= item.Length * 8;

                        // of a send of segments, the packets after it of its length, each of the budget as the first
                        if (_sendSegments != null)
                        {
                            _budget -= item.Length * 8;
                            while (batched < MaxBatch - 1 && _count > 0 && _queue[_head].Length == item.Length
                                && (batched + 2) * item.Length <= MaxBatchBytes && Refill() > 0)
                            {
                                _batch[batched++] = _queue[_head];
                                _queue[_head] = default;
                                _head = (_head + 1) % MaxQueued;
                                _count--;
                                _queuedBits -= item.Length * 8;
                                _budget -= item.Length * 8;
                            }
                            _budget += item.Length * 8;
                        }
                    }
                    _budget -= item.Length * 8;
                }
                if (batched == 0)
                    Transmit(item.Buffer, item.Length, item.TransportSequence);
                else
                    TransmitBatch(item, batched);
            }
        }

        // the first packet and the batched after it, of one buffer, of one call of _sendSegments
        private void TransmitBatch((byte[] Buffer, int Length, int TransportSequence) first, int batched)
        {
            byte[] buffer = t_batchBuffer ??= new byte[MaxBatchBytes];
            int length = first.Length;
            try
            {
                Buffer.BlockCopy(first.Buffer, 0, buffer, 0, length);
                for (int i = 0; i < batched; i++)
                    Buffer.BlockCopy(_batch[i].Buffer, 0, buffer, (i + 1) * length, length);
                _sendSegments(buffer, (batched + 1) * length, length);
                _sent(first.TransportSequence, length);
                for (int i = 0; i < batched; i++)
                    _sent(_batch[i].TransportSequence, length);
            }
            finally
            {
                Return(first.Buffer);
                for (int i = 0; i < batched; i++)
                {
                    Return(_batch[i].Buffer);
                    _batch[i] = default;
                }
            }
        }

        /// <summary>Ends it: what is queued is not sent, its buffers returned.</summary>
        public void Dispose()
        {
            lock (_queue)
            {
                if (_closed)
                    return;
                _closed = true;
                _queuedBits = 0;
                for (; _count > 0; _count--)
                {
                    Return(_queue[_head].Buffer);
                    _queue[_head] = default;
                    _head = (_head + 1) % MaxQueued;
                }
                for (; _firstCount > 0; _firstCount--)
                {
                    Return(_first[_firstHead].Buffer);
                    _first[_firstHead] = default;
                    _firstHead = (_firstHead + 1) % MaxFirst;
                }
            }
        }
    }

    /// <summary>
    /// A thread of the pacers' - one of each processor, each pacer of one of them in turn: of the pacers of a queue,
    /// what their budgets let go, then a wait of the soonest budget, or of a queue more.
    /// </summary>
    internal sealed class PacerThread
    {
        private static readonly PacerThread[] Threads = CreateThreads();
        private static int _next;

        // of Add, without a lock: of a lock and a pulse of each, of each packet of audio of every pacer - its pacer drained of
        //  each 20 ms - 1000 viewers' 50,000 a second waited on the 4 threads' locks. The thread woken of Add only asleep.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Pacer> _added = new System.Collections.Concurrent.ConcurrentQueue<Pacer>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private int _sleeping;
        // of the thread's own: the pacers it drains
        private readonly List<Pacer> _listed = new List<Pacer>();

        private PacerThread()
        {
            new Thread(Run) { IsBackground = true, Name = "Pacer" }.Start();
        }

        private static PacerThread[] CreateThreads()
        {
            // one of each core: of 4, of 1500 viewers of a stream each sent 32,000 packets a second and fell behind, their pacers
            //  holding 100 packets of each viewer
            var threads = new PacerThread[Math.Max(1, Environment.ProcessorCount)];
            for (int i = 0; i < threads.Length; i++)
                threads[i] = new PacerThread();
            return threads;
        }

        public static PacerThread Next() => Threads[(Interlocked.Increment(ref _next) & int.MaxValue) % Threads.Length];

        /// <summary>A pacer of a queue to drain.</summary>
        public void Add(Pacer pacer)
        {
            _added.Enqueue(pacer);
            if (Interlocked.Exchange(ref _sleeping, 0) == 1)
                _wake.Set();
        }

        private void Run()
        {
            int wait = Timeout.Infinite;
            while (true)
            {
                if (_added.IsEmpty)
                {
                    // asleep before the queue is looked at again, as Add queues before it looks: a pacer added meanwhile is
                    //  seen here, or its Add sees this asleep and wakes it
                    Volatile.Write(ref _sleeping, 1);
                    Interlocked.MemoryBarrier();
                    if (_added.IsEmpty)
                        _wake.WaitOne(wait);
                    Volatile.Write(ref _sleeping, 0);
                }
                // the local null of the last TryDequeue: no pacer kept alive through the wait, of a debug build
                while (_added.TryDequeue(out Pacer added))
                {
                    // of a packet to an empty queue: drained at once
                    added.DueAt = 0;
                    if (!added.Listed)
                    {
                        added.Listed = true;
                        _listed.Add(added);
                    }
                }

                // of each pacer, not yet due, its time waited for rather than drained: of a drain of all of each wake-up, of
                //  1000 viewers each thread locked its 125 pacers of each millisecond, a fifth of the proxy's CPU, and the
                //  audio sent to a pacer being drained waited on its lock
                wait = Timeout.Infinite;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = _listed.Count - 1; i >= 0; i--)
                {
                    long due = _listed[i].DueAt;
                    if (due > now)
                    {
                        int until = (int)Math.Max(1, (due - now) * 1000 / System.Diagnostics.Stopwatch.Frequency);
                        if (wait == Timeout.Infinite || until < wait)
                            wait = until;
                        continue;
                    }
                    int next;
                    try
                    {
                        next = _listed[i].Drain();
                    }
                    catch (Exception)
                    {
                        // of a send that threw: as of a thread of its own, which it ended
                        next = -1;
                    }
                    if (next < 0)
                    {
                        _listed[i].Listed = false;
                        _listed[i] = _listed[_listed.Count - 1];
                        _listed.RemoveAt(_listed.Count - 1);
                    }
                    else
                    {
                        _listed[i].DueAt = now + next * System.Diagnostics.Stopwatch.Frequency / 1000;
                        if (wait == Timeout.Infinite || next < wait)
                            wait = next;
                    }
                }
            }
        }
    }
}
