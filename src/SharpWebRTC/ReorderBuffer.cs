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
using System.Diagnostics;

namespace SharpWebRTC
{
    /// <summary>
    /// Delivers packets from one of the peer's sources in sequence-number order: a packet after a gap is held until the gap
    /// is filled (by a retransmission its NACK requested) or until the first held packet has waited for the delay, when the
    /// gap is given up on. A packet older than what was already delivered, or a duplicate, is dropped. Held packets are copied
    /// into buffers from the array pool, returned once delivered; nothing else allocates. Packets are delivered one at a
    /// time, under its lock.
    /// </summary>
    internal sealed class ReorderBuffer : IDisposable
    {
        public const int Window = 512;

        private readonly byte[][] _buffers = new byte[Window][];
        private readonly int[] _lengths = new int[Window];
        private readonly long[] _sequences = new long[Window];
        private readonly long[] _heldAt = new long[Window];
        private readonly DateTime[] _arrivals = new DateTime[Window];
        private readonly MediaTrack[] _tracks = new MediaTrack[Window];
        private readonly long _delay;
        private readonly Action<MediaTrack, byte[], int, DateTime> _deliver;
        private long _next = -1;
        private long _highest = -1;
        private int _held;
        private bool _disposed;

        /// <param name="delay">How long to wait for a gap to be filled, in Stopwatch ticks.</param>
        /// <param name="deliver">Delivers a packet with its track, buffer, length and arrival time; the buffer belongs to the reorder buffer again once it returns.</param>
        public ReorderBuffer(long delay, Action<MediaTrack, byte[], int, DateTime> deliver)
        {
            _delay = delay;
            _deliver = deliver;
            for (int i = 0; i < Window; i++)
                _sequences[i] = -1;
        }

        /// <summary>The number of packets held because of a gap before them.</summary>
        public int Held { get { lock (_buffers) return _held; } }

        /// <summary>
        /// Inserts a received packet with its sequence number: it is delivered now if there is no gap before it, or held.
        /// A null packet (a sequence number in the source's sequence used by a FEC packet) delivers nothing but leaves no gap.
        /// </summary>
        public void Insert(MediaTrack track, ushort sequence, byte[] packet, int length, DateTime arrival, long now)
        {
            lock (_buffers)
            {
                if (_disposed)
                    return;
                long unwrapped = _highest < 0 ? sequence : _highest + (short)(ushort)(sequence - (ushort)_highest);
                if (_next < 0)
                    _next = unwrapped;
                if (unwrapped < _next)
                    return;
                if (unwrapped == _next && _held == 0)
                {
                    // no gap: deliver it straight from the caller's buffer
                    _next++;
                    if (unwrapped > _highest)
                        _highest = unwrapped;
                    if (packet != null)
                        _deliver(track, packet, length, arrival);
                    return;
                }
                if (unwrapped - _next >= Window)
                {
                    // a jump past the window: deliver what is held as it is and give up on the gaps
                    for (long s = _next; s <= _highest; s++)
                        Release(s);
                    _next = unwrapped;
                }
                int slot = (int)(unwrapped % Window);
                if (_sequences[slot] == unwrapped)
                    return;
                byte[] copy = null;
                if (packet != null)
                {
                    copy = ArrayPool<byte>.Shared.Rent(length);
                    Buffer.BlockCopy(packet, 0, copy, 0, length);
                }
                _buffers[slot] = copy;
                _lengths[slot] = length;
                _sequences[slot] = unwrapped;
                _heldAt[slot] = now;
                _arrivals[slot] = arrival;
                _tracks[slot] = track;
                _held++;
                if (unwrapped > _highest)
                    _highest = unwrapped;
                Flush(now);
            }
        }

        /// <summary>Advances time: gaps that have been waited for long enough are given up on, and the packets after them delivered.</summary>
        public void Tick(long now)
        {
            lock (_buffers)
            {
                if (!_disposed && _held > 0)
                    Flush(now);
            }
        }

        // called holding the lock on _buffers: delivers the next packets in order; at a gap, skips to the first packet held
        // after it once that one has waited for the delay
        private void Flush(long now)
        {
            while (_held > 0)
            {
                int slot = (int)(_next % Window);
                if (_sequences[slot] == _next)
                {
                    Release(_next);
                    _next++;
                    continue;
                }
                long first = -1;
                for (long s = _next + 1; s <= _highest; s++)
                {
                    if (_sequences[s % Window] == s)
                    {
                        first = s;
                        break;
                    }
                }
                if (first < 0 || now - _heldAt[first % Window] < _delay)
                    return;
                _next = first;
            }
        }

        private void Release(long sequence)
        {
            int slot = (int)(sequence % Window);
            if (_sequences[slot] != sequence)
                return;
            byte[] buffer = _buffers[slot];
            var track = _tracks[slot];
            _buffers[slot] = null;
            _tracks[slot] = null;
            _sequences[slot] = -1;
            _held--;
            if (buffer == null)
                return;
            try
            {
                _deliver(track, buffer, _lengths[slot], _arrivals[slot]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>Stops the buffer: held packets are not delivered, and their buffers are returned.</summary>
        public void Dispose()
        {
            lock (_buffers)
            {
                if (_disposed)
                    return;
                _disposed = true;
                for (int i = 0; i < Window; i++)
                {
                    if (_buffers[i] != null)
                        ArrayPool<byte>.Shared.Return(_buffers[i]);
                    _buffers[i] = null;
                    _tracks[i] = null;
                    _sequences[i] = -1;
                }
                _held = 0;
            }
        }

        public static long Ticks(TimeSpan delay) => (long)(delay.TotalSeconds * Stopwatch.Frequency);
    }
}
