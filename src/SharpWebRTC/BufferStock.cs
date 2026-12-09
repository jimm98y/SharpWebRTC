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
    /// Buffers of one length the senders of the process share: what each lets go of its own trim, taken by the next that
    /// needs one before a new one is made. Of a sender's own free buffers trimmed of the fewest free of a period, the next
    /// period's peak a little higher made them again - of 200 viewers, 33 buffers a second. Of the process's, the peaks of
    /// many senders are of a steadier sum. Of each period, as many as were never taken in it are let go to the GC.
    /// </summary>
    internal sealed class BufferStock
    {
        /// <summary>Of the payloads kept of the senders' histories, of their copies shared.</summary>
        public static readonly BufferStock History = new BufferStock(1500, 1 << 16);

        /// <summary>Of the packets of the pacers.</summary>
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

        // of the tests
        internal int Count
        {
            get
            {
                lock (_stock)
                    return _count;
            }
        }

        /// <summary>A buffer of its length: of the stock, else a new one.</summary>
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

        /// <summary>A buffer back: of its length, to the stock while there is room; else to the GC.</summary>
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
