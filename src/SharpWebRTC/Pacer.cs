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

        private readonly Func<byte[], int, bool> _send;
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
        private bool _closed;
        private readonly PacerThread _thread;
        // of _queue held: whether its thread has it to drain
        private bool _scheduled;
        // of its thread's alone: whether it is of the pacers the thread drains
        internal bool Listed;

        /// <param name="send">Sends a packet: of its buffer and length.</param>
        /// <param name="sent">Of a packet sent: its transport-wide sequence number - of -1 of none - and its length.</param>
        public Pacer(Func<byte[], int, bool> send, Action<int, int> sent, long rate)
        {
            _send = send;
            _sent = sent;
            _rate = rate;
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
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // the budget of the time since it was last refilled, of bits; of _queue held
        private double Refill()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double seconds = (now - _budgetAt) / (double)System.Diagnostics.Stopwatch.Frequency;
            _budgetAt = now;
            _effectiveRate = _rate;
            if (_count > 0)
            {
                double left = Math.Max(0.010, MaxQueueSeconds - (now - _queuedAt[_head]) / (double)System.Diagnostics.Stopwatch.Frequency);
                _effectiveRate = Math.Max(_rate, (long)(_queuedBits / left));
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
                    ArrayPool<byte>.Shared.Return(_queue[_head].Buffer);
                    _queue[_head] = default;
                    _head = (_head + 1) % MaxQueued;
                }
                for (; _firstCount > 0; _firstCount--)
                {
                    ArrayPool<byte>.Shared.Return(_first[_firstHead].Buffer);
                    _first[_firstHead] = default;
                    _firstHead = (_firstHead + 1) % MaxFirst;
                }
            }
        }
    }

    /// <summary>
    /// A thread of the pacers' - of half the processors, up to 4, each pacer of one of them in turn: of the pacers of a queue,
    /// what their budgets let go, then a wait of the soonest budget, or of a queue more.
    /// </summary>
    internal sealed class PacerThread
    {
        private static readonly PacerThread[] Threads = CreateThreads();
        private static int _next;

        private readonly object _lock = new object();
        // of Add, of _lock held
        private readonly List<Pacer> _added = new List<Pacer>();
        // of the thread's own: the pacers it drains
        private readonly List<Pacer> _listed = new List<Pacer>();

        private PacerThread()
        {
            new Thread(Run) { IsBackground = true, Name = "Pacer" }.Start();
        }

        private static PacerThread[] CreateThreads()
        {
            var threads = new PacerThread[Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2))];
            for (int i = 0; i < threads.Length; i++)
                threads[i] = new PacerThread();
            return threads;
        }

        public static PacerThread Next() => Threads[(Interlocked.Increment(ref _next) & int.MaxValue) % Threads.Length];

        /// <summary>A pacer of a queue to drain.</summary>
        public void Add(Pacer pacer)
        {
            lock (_lock)
            {
                _added.Add(pacer);
                Monitor.Pulse(_lock);
            }
        }

        private void Run()
        {
            int wait = Timeout.Infinite;
            while (true)
            {
                lock (_lock)
                {
                    if (_added.Count == 0)
                        Monitor.Wait(_lock, wait);
                    // by index: no local of the last pacer, which a debug build would keep alive through the wait
                    for (int i = 0; i < _added.Count; i++)
                    {
                        if (!_added[i].Listed)
                        {
                            _added[i].Listed = true;
                            _listed.Add(_added[i]);
                        }
                    }
                    _added.Clear();
                }

                wait = Timeout.Infinite;
                for (int i = _listed.Count - 1; i >= 0; i--)
                {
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
                    else if (wait == Timeout.Infinite || next < wait)
                        wait = next;
                }
            }
        }
    }
}
