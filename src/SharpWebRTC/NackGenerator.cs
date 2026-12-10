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

namespace SharpWebRTC
{
    /// <summary>
    /// Tracks packets missing from one of the peer's sources, found from gaps in its sequence numbers, and requests them again
    /// with a generic NACK (RFC 4585 6.2.1): each is requested as soon as it is found missing, and again every
    /// <see cref="RetryInterval"/> until it arrives, at most <see cref="MaxRetries"/> times; once it is older than the window,
    /// it is no longer requested. It does not allocate: the missing packets are kept in a ring the size of the window.
    /// </summary>
    internal sealed class NackGenerator
    {
        public const int Window = 512;
        public const int MaxRetries = 10;
        public const long RetryInterval = 100_000; // microseconds
        // the most entries in one NACK; each covers a packet plus a bit for each of the 16 after it
        public const int MaxEntries = 32;

        // for each slot: the missing unwrapped sequence number (-1 if none), when it was last requested, and how many times
        private readonly long[] _missing = new long[Window];
        private readonly long[] _askedAt = new long[Window];
        private readonly byte[] _asked = new byte[Window];
        private long _highest = -1;
        private int _count;

        public NackGenerator(uint ssrc)
        {
            Ssrc = ssrc;
            for (int i = 0; i < Window; i++)
                _missing[i] = -1;
        }

        public uint Ssrc { get; }

        /// <summary>The number of NACKs written.</summary>
        public long Sent { get { lock (_missing) return _sent; } }

        private long _sent;

        /// <summary>The number of packets currently missing.</summary>
        public int Missing { get { lock (_missing) return _count; } }

        /// <summary>Records a packet arriving from the source: packets in a gap before it become missing; a missing one is marked found.</summary>
        public void Received(ushort sequence)
        {
            lock (_missing)
            {
                if (_highest < 0)
                {
                    _highest = sequence;
                    return;
                }
                long unwrapped = _highest + (short)(ushort)(sequence - (ushort)_highest);
                if (unwrapped - _highest >= Window)
                {
                    // after a jump past the window, nothing previously missing is requested any more, nor the oldest part of the gap
                    for (int i = 0; i < Window; i++)
                        _missing[i] = -1;
                    _count = 0;
                    for (long s = unwrapped - Window + 1; s < unwrapped; s++)
                        Add(s);
                    _highest = unwrapped;
                }
                else if (unwrapped > _highest)
                {
                    // stop requesting what the window moved past, and start requesting the gap
                    for (long s = _highest + 1; s <= unwrapped; s++)
                        Remove(s - Window);
                    for (long s = _highest + 1; s < unwrapped; s++)
                        Add(s);
                    _highest = unwrapped;
                }
                else
                {
                    Remove(unwrapped);
                }
            }
        }

        private void Add(long sequence)
        {
            int slot = (int)(sequence % Window);
            if (_missing[slot] < 0)
                _count++;
            _missing[slot] = sequence;
            _askedAt[slot] = 0;
            _asked[slot] = 0;
        }

        private void Remove(long sequence)
        {
            if (sequence < 0)
                return;
            int slot = (int)(sequence % Window);
            if (_missing[slot] != sequence)
                return;
            _missing[slot] = -1;
            _count--;
        }

        /// <summary>
        /// Writes a NACK for the packets due to be requested now into the span (12 bytes plus 4 for each of up to
        /// <see cref="MaxEntries"/> entries), from the sender's source. Returns its length, or 0 if there is nothing to request.
        /// </summary>
        public int Write(Span<byte> packet, uint senderSsrc, long nowMicroseconds)
        {
            lock (_missing)
            {
                if (_count == 0)
                    return 0;
                int entries = 0;
                long pid = -1;
                int blp = 0;
                for (long s = Math.Max(0, _highest - Window + 1); s <= _highest; s++)
                {
                    int slot = (int)(s % Window);
                    if (_missing[slot] != s)
                        continue;
                    if (_asked[slot] >= MaxRetries)
                    {
                        // requested the maximum number of times: give up on it
                        Remove(s);
                        continue;
                    }
                    if (_askedAt[slot] != 0 && nowMicroseconds - _askedAt[slot] < RetryInterval)
                        continue;
                    if (pid >= 0 && s - pid <= 16)
                    {
                        blp |= 1 << (int)(s - pid - 1);
                    }
                    else
                    {
                        if (pid >= 0)
                            WriteEntry(packet, entries++, pid, blp);
                        if (entries == MaxEntries)
                            break;
                        pid = s;
                        blp = 0;
                    }
                    _askedAt[slot] = nowMicroseconds;
                    _asked[slot]++;
                }
                if (pid >= 0 && entries < MaxEntries)
                    WriteEntry(packet, entries++, pid, blp);
                if (entries == 0)
                    return 0;
                int length = 12 + 4 * entries;
                _sent++;
                packet[0] = 0x81;
                packet[1] = 205;
                BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), (ushort)(length / 4 - 1));
                BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(4), senderSsrc);
                BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8), Ssrc);
                return length;
            }
        }

        private static void WriteEntry(Span<byte> packet, int entry, long pid, int blp)
        {
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(12 + 4 * entry), (ushort)pid);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(14 + 4 * entry), (ushort)blp);
        }
    }
}
