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
using System.Diagnostics;

namespace SharpWebRTC
{
    /// <summary>
    /// Buffers of one length shared by all senders in the process: what each sender releases when it trims its own is taken
    /// by the next one that needs a buffer, before a new one is allocated. When a sender trimmed its own free buffers down to
    /// the lowest free count of a period, the next period's slightly higher peak allocated them again - with 200 viewers, 33
    /// buffers a second. Across the process, the peaks of many senders add up to a steadier sum. Each period, as many
    /// buffers as were never taken during it are released to the GC.
    /// </summary>
    internal sealed class BufferStock
    {
        /// <summary>For the payloads kept in the senders' histories, and for their shared copies.</summary>
        public static readonly BufferStock History = new BufferStock(1500, 1 << 16);

        /// <summary>For the pacers' packets.</summary>
        public static readonly BufferStock Pacer = new BufferStock(2048, 1 << 16);

        private readonly byte[][] _stock;
        private int _count, _low;
        private long _trimmedAt = Stopwatch.GetTimestamp();
        private readonly long _trimEvery;

        public BufferStock(int length, int most, double trimSeconds = 300)
        {
            Length = length;
            _stock = new byte[most][];
            _trimEvery = (long)(trimSeconds * Stopwatch.Frequency);
        }

        /// <summary>The length of its buffers.</summary>
        public int Length { get; }

        // for the tests
        internal int Count
        {
            get
            {
                lock (_stock)
                    return _count;
            }
        }

        /// <summary>Takes a buffer of its length: from the stock, else a new one.</summary>
        public byte[] Take()
        {
            lock (_stock)
            {
                if (_count > 0)
                {
                    byte[] buffer = _stock[--_count];
                    _stock[_count] = null;
                    if (_count < _low)
                        _low = _count;
                    return buffer;
                }
            }
            return new byte[Length];
        }

        /// <summary>Gives a buffer back: one of its length goes to the stock while there is room; anything else to the GC.</summary>
        public void Give(byte[] buffer)
        {
            if (buffer == null || buffer.Length != Length)
                return;
            lock (_stock)
            {
                if (_count < _stock.Length)
                    _stock[_count++] = buffer;
                long now = Stopwatch.GetTimestamp();
                if (now - _trimmedAt >= _trimEvery)
                {
                    _trimmedAt = now;
                    for (int trim = _low; trim > 0 && _count > 0; trim--)
                        _stock[--_count] = null;
                    _low = _count;
                }
            }
        }
    }
}
