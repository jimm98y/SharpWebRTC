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
    /// The packets of a source of the peer's, handed up in the order of their sequence numbers: one after a gap held until
    /// the gap is filled - of a retransmission its NACK asked for - or until the first held has waited the delay, when the
    /// gap is given up on. Of one older than what was handed up, or of one twice, dropped. What is held is copied into
    /// buffers of the array pool, returned once handed up; of no allocation else. Handed up under its lock, one at a time.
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

        /// <param name="delay">How long a gap is waited for, of the Stopwatch's ticks.</param>
        /// <param name="deliver">Hands a packet up: of its track, its buffer, its length and arrival; the buffer is the buffer's own again once it returns.</param>
        public ReorderBuffer(long delay, Action<MediaTrack, byte[], int, DateTime> deliver)
        {
            _delay = delay;
            _deliver = deliver;
            for (int i = 0; i < Window; i++)
                _sequences[i] = -1;
        }

        /// <summary>The packets held, of a gap before them.</summary>
        public int Held { get { lock (_buffers) return _held; } }

        /// <summary>
        /// A packet received, of its sequence number: handed up now, of no gap before it, or held. Of a packet of null - of a
        /// sequence number of the source a FEC packet took - nothing handed up of it, but no gap either.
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
                    // of no gap, handed up as it is, of the caller's buffer
                    _next++;
                    if (unwrapped > _highest)
                        _highest = unwrapped;
                    if (packet != null)
                        _deliver(track, packet, length, arrival);
                    return;
                }
                if (unwrapped - _next >= Window)
                {
                    // of a jump past the window: what is held handed up as it is, the gaps given up on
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

        /// <summary>Of the time gone by: the gaps waited for long enough given up on, and what was after them handed up.</summary>
        public void Tick(long now)
        {
            lock (_buffers)
            {
                if (!_disposed && _held > 0)
                    Flush(now);
            }
        }

        // of _buffers held: what is next handed up; of a gap, the first held after it once it has waited the delay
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

        /// <summary>Ends it: what is held is not handed up, its buffers returned.</summary>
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
