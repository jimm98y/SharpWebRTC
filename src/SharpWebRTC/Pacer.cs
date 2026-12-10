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
    /// Sends video packets at a set rate - for GCC, 2.5 times the estimate (draft-ietf-rmcat-gcc-02 section 4) - rather than
    /// a whole frame at once, which would build a queue on the very path the estimate is meant to detect. When the queue is
    /// empty and budget is left, a packet is sent immediately; otherwise it is sent in order by one of the few threads that
    /// all pacers share (<see cref="PacerThread"/>): with a thread per pacer, a server with 200 viewers had 200 threads
    /// waiting. The pacer takes ownership of each packet it is given, a buffer from the array pool, and returns it once sent;
    /// when the queue is full, new packets are sent immediately, since a sender faster than the rate should not be held back
    /// for seconds. Allocation-free: the queue is a ring of the buffers it is given.
    /// </summary>
    internal sealed class Pacer : IDisposable
    {
        private const int MaxQueued = 2048;
        // audio: a second of 20 ms packets, with headroom
        private const int MaxFirst = 64;
        // the most budget that may build up while the thread is paused: with a 15 ms timer, a burst of at most 40 ms
        private const double MaxBudgetSeconds = 0.040;
        // no packet stays queued longer than this (libwebrtc's pacer uses 2 s): when the rate would not send the queue in
        //  time, the rate is raised to send it by its oldest packet's deadline - so the queue holds at most about 2 s of the
        //  bitrate rather than its 2048 packets, which with an estimate that had fallen low was 2.4 MB per viewer
        private const double MaxQueueSeconds = 2.0;

        // the buffers for its packets, a stack under its own lock: rented by the sending threads, returned by the pacer's
        //  thread. With ArrayPool<byte>.Shared alone, a stream with 1000 viewers queued more buffers than its per-core caches
        //  hold, and most were new arrays. Sized to what the queue holds: with 128, a 4K key frame of 1.5 MB (1280 packets)
        //  had the rest allocated new, 75 MB/s with 128 viewers and 1.5 GB of gen1. Every 2 minutes, the buffers not taken
        //  during that period (the lowest spare count in it) are released - with 30 s, a key frame that large once a minute
        //  had all of them allocated again each time
        private const int BufferSize = 2048, MaxSpare = MaxQueued + MaxFirst, TrimSeconds = 120;
        private readonly byte[][] _spare = new byte[MaxSpare][];
        private int _spareCount, _spareLow;
        private long _trimmedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        private readonly Func<byte[], int, bool> _send;
        private readonly Action<int, int> _sent;
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _queue = new (byte[], int, int)[MaxQueued];
        private int _head, _count;
        // audio, sent ahead of any queued video without waiting for budget (as libwebrtc's pacer does): when video is
        //  queued, sent in order by the pacer's thread; otherwise by the sender's thread
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _first = new (byte[], int, int)[MaxFirst];
        private int _firstHead, _firstCount;
        private double _budget;
        private long _budgetAt;
        private long _rate;
        // the bits in _queue, when each of its packets was queued, and the rate used at the last budget refill: the
        //  estimate's, or higher when needed to send the queue by its oldest packet's deadline
        private long _queuedBits;
        private readonly long[] _queuedAt = new long[MaxQueued];
        private long _effectiveRate = 1;
        // a floor based on the rate the video arrives at (when above 0): the factor, and the arrival rate over the last two
        //  half seconds - for a forwarded camera, with no encoder to follow the estimate, an estimate below that rate only
        //  delayed the video
        private readonly double _sourceFactor;
        private long _sourceBits, _sourceAt = System.Diagnostics.Stopwatch.GetTimestamp(), _sourceRate, _lastSourceRate;
        private bool _closed;
        private readonly PacerThread _thread;
        // guarded by _queue: whether its thread has it to drain
        private bool _scheduled;
        // used only by its thread: whether it is among the pacers the thread drains
        internal bool Listed;
        // used only by its thread: when it is next due to be drained, in Stopwatch ticks; 0 means immediately
        internal long DueAt;

        /// <param name="send">Sends a packet, given its buffer and length.</param>
        /// <param name="sent">Called once a packet is sent, with its transport-wide sequence number (-1 if none) and its length.</param>
        /// <param name="sourceFactor">When above 0, sets the minimum rate to this many times the rate the video arrives at.</param>
        public Pacer(Func<byte[], int, bool> send, Action<int, int> sent, long rate, double sourceFactor = 0)
        {
            _send = send;
            _sent = sent;
            _rate = rate;
            _sourceFactor = sourceFactor;
            _budgetAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _thread = PacerThread.Next();
        }

        /// <summary>The rate, in bits per second, that packets are sent at.</summary>
        public long Rate
        {
            get { lock (_queue) return _rate; }
            set { lock (_queue) _rate = Math.Max(1, value); }
        }

        /// <summary>The number of packets waiting.</summary>
        public int Queued { get { lock (_queue) return _count; } }

        /// <summary>Sends a packet in a buffer from the array pool, which the pacer now owns: immediately, or when its turn comes.</summary>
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
                    // the thread does not have this queue yet: hand it over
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
        /// Sends an audio packet on the pacer's thread, ahead of any queued video, without waiting for budget; its length is
        /// still charged to the budget. If the pacer is closed or its audio queue is full, the packet is sent immediately.
        /// </summary>
        public bool SendFirst(byte[] buffer, int length, int transportSequence)
        {
            bool wake = false;
            lock (_queue)
            {
                // when nothing is queued, sent on the sender's thread: waking the pacer's thread for every audio packet
                //  cost a twentieth of the proxy's CPU
                if (!_closed && _firstCount < MaxFirst && (_count > 0 || _firstCount > 0 || _scheduled))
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

        /// <summary>Rents a buffer for a packet to send through the pacer, taking one of its own spares first.</summary>
        public byte[] Rent(int length)
        {
            if (length > BufferSize)
                return ArrayPool<byte>.Shared.Rent(length);
            lock (_spare)
            {
                if (_spareCount > 0)
                {
                    byte[] spare = _spare[--_spareCount];
                    _spare[_spareCount] = null;
                    if (_spareCount < _spareLow)
                        _spareLow = _spareCount;
                    return spare;
                }
            }
            return BufferStock.Pacer.Take();
        }

        /// <summary>Takes a buffer back, keeping it as a spare while there is room.</summary>
        public void Return(byte[] buffer)
        {
            lock (_spare)
            {
                if (buffer.Length == BufferSize && _spareCount < MaxSpare)
                {
                    _spare[_spareCount++] = buffer;
                    buffer = null;
                }
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now - _trimmedAt >= TrimSeconds * System.Diagnostics.Stopwatch.Frequency)
                {
                    _trimmedAt = now;
                    // to the process's stock rather than to the GC: Rent falls back to it when no spare is left, for this
                    //  pacer's next burst or another's - ArrayPool<byte>.Shared's per-core caches held few of them, and the
                    //  rest were allocated again
                    for (int trim = Math.Min(_spareLow, _spareCount); trim > 0; trim--)
                    {
                        BufferStock.Pacer.Give(_spare[--_spareCount]);
                        _spare[_spareCount] = null;
                    }
                    _spareLow = _spareCount;
                }
            }
            if (buffer == null)
                return;
            if (buffer.Length == BufferSize)
                BufferStock.Pacer.Give(buffer);
            else
                ArrayPool<byte>.Shared.Return(buffer);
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

        // adds the budget, in bits, for the time since the last refill; _queue must be held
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
        /// Called by its thread: sends as much of the queue as the budget allows. Returns the milliseconds to wait for budget
        /// for the next packet (1 to 5), or -1 when the queue is empty or the pacer is closed, after which the thread drops it.
        /// </summary>
        internal int Drain()
        {
            while (true)
            {
                (byte[] Buffer, int Length, int TransportSequence) item;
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
                    }
                    _budget -= item.Length * 8;
                }
                Transmit(item.Buffer, item.Length, item.TransportSequence);
            }
        }

        /// <summary>Closes the pacer: queued packets are not sent, and their buffers are returned.</summary>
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
            // hand its spares to the process's stock, for the next viewer
            lock (_spare)
            {
                for (; _spareCount > 0; _spareCount--)
                {
                    BufferStock.Pacer.Give(_spare[_spareCount - 1]);
                    _spare[_spareCount - 1] = null;
                }
                _spareLow = 0;
            }
        }
    }

    /// <summary>
    /// A thread shared by pacers - one per processor, with pacers assigned to them in turn: it sends what the budget of
    /// each pacer with a queue allows, then waits until the soonest budget is available or another queue arrives.
    /// </summary>
    internal sealed class PacerThread
    {
        private static readonly PacerThread[] Threads = CreateThreads();
        private static int _next;

        // for Add, which takes no lock: with a lock and a pulse on every call - for every audio packet of every pacer, each
        //  pacer drained every 20 ms - 1000 viewers' 50,000 calls a second waited on the 4 threads' locks. Add wakes the
        //  thread only when it is asleep.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Pacer> _added = new System.Collections.Concurrent.ConcurrentQueue<Pacer>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private int _sleeping;
        // used only by the thread: the pacers it drains
        private readonly List<Pacer> _listed = new List<Pacer>();

        private PacerThread()
        {
            new Thread(Run) { IsBackground = true, Name = "Pacer" }.Start();
        }

        private static PacerThread[] CreateThreads()
        {
            // one per core: with 4 threads and a stream with 1500 viewers, each thread sent 32,000 packets a second and fell
            //  behind, with 100 packets held in each viewer's pacer
            var threads = new PacerThread[Math.Max(1, Environment.ProcessorCount)];
            for (int i = 0; i < threads.Length; i++)
                threads[i] = new PacerThread();
            return threads;
        }

        public static PacerThread Next() => Threads[(Interlocked.Increment(ref _next) & int.MaxValue) % Threads.Length];

        /// <summary>Hands over a pacer that has a queue to drain.</summary>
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
                    // marked asleep before the queue is checked again, as Add enqueues before it checks: a pacer added
                    //  meanwhile is either seen here, or its Add sees the thread asleep and wakes it
                    Volatile.Write(ref _sleeping, 1);
                    Interlocked.MemoryBarrier();
                    if (_added.IsEmpty)
                        _wake.WaitOne(wait);
                    Volatile.Write(ref _sleeping, 0);
                }
                // the last TryDequeue leaves the local null, so no pacer is kept alive through the wait in a debug build
                while (_added.TryDequeue(out Pacer added))
                {
                    // a packet was added to an empty queue: drain it immediately
                    added.DueAt = 0;
                    if (!added.Listed)
                    {
                        added.Listed = true;
                        _listed.Add(added);
                    }
                }

                // a pacer that is not yet due is waited for rather than drained: when all were drained on every wake-up,
                //  with 1000 viewers each thread locked its 125 pacers every millisecond, costing a fifth of the proxy's
                //  CPU, and audio sent to a pacer being drained waited on its lock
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
                        // the send threw: drop the pacer, as when each pacer had its own thread and the exception ended it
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
