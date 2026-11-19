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
using System.Threading;

namespace SharpWebRTC
{
    /// <summary>
    /// The packets of video sent at a rate - of GCC, 2.5 times the estimate (draft-ietf-rmcat-gcc-02 4) - rather than a frame
    /// of them at once, which would build a queue on the path the estimate is to see. Of a queue empty and a budget left, a
    /// packet goes at once; else in its order, of a thread of its own. Each packet the pacer is given is its own, of the
    /// array pool, returned once sent; of a queue full, what comes goes at once, as a sender too fast for the rate is not to
    /// be held back of seconds. Of no allocation: the queue is a ring of the buffers given.
    /// </summary>
    internal sealed class Pacer : IDisposable
    {
        private const int MaxQueued = 2048;
        // the budget a pause of the thread may let build: of a timer of 15 ms, a burst of 40 ms at most
        private const double MaxBudgetSeconds = 0.040;

        private readonly Func<byte[], int, bool> _send;
        private readonly Action<int, int> _sent;
        private readonly (byte[] Buffer, int Length, int TransportSequence)[] _queue = new (byte[], int, int)[MaxQueued];
        private int _head, _count;
        private double _budget;
        private long _budgetAt;
        private long _rate;
        private bool _closed;
        private readonly Thread _thread;

        /// <param name="send">Sends a packet: of its buffer and length.</param>
        /// <param name="sent">Of a packet sent: its transport-wide sequence number - of -1 of none - and its length.</param>
        public Pacer(Func<byte[], int, bool> send, Action<int, int> sent, long rate)
        {
            _send = send;
            _sent = sent;
            _rate = rate;
            _budgetAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _thread = new Thread(Run) { IsBackground = true, Name = "Pacer" };
            _thread.Start();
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
            lock (_queue)
            {
                if (!_closed && (_count > 0 || Refill() <= 0) && _count < MaxQueued)
                {
                    _queue[(_head + _count) % MaxQueued] = (buffer, length, transportSequence);
                    // of a queue empty, the thread waits of no end; else of the budget's time, which a packet more does not change
                    if (_count++ == 0)
                        Monitor.Pulse(_queue);
                    return true;
                }
                _budget -= length * 8;
            }
            return Transmit(buffer, length, transportSequence);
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
            _budget = Math.Min(_rate * MaxBudgetSeconds, _budget + _rate * seconds);
            return _budget;
        }

        private void Run()
        {
            while (true)
            {
                (byte[] Buffer, int Length, int TransportSequence) item;
                lock (_queue)
                {
                    while (!_closed && (_count == 0 || Refill() <= 0))
                    {
                        // of a budget spent, the time to earn back what it is short of, at most 5 ms
                        int wait = _count == 0 ? Timeout.Infinite : Math.Max(1, Math.Min(5, (int)(-_budget * 1000 / _rate)));
                        Monitor.Wait(_queue, wait);
                    }
                    if (_closed)
                        return;
                    item = _queue[_head];
                    _queue[_head] = default;
                    _head = (_head + 1) % MaxQueued;
                    _count--;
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
                for (; _count > 0; _count--)
                {
                    ArrayPool<byte>.Shared.Return(_queue[_head].Buffer);
                    _queue[_head] = default;
                    _head = (_head + 1) % MaxQueued;
                }
                Monitor.PulseAll(_queue);
            }
        }
    }
}
