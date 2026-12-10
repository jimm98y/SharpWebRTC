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

using Org.BouncyCastle.Tls;
using SharpICE;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC
{
    /// <summary>
    /// Carries DTLS datagrams (RFC 7983: first byte 20 to 63) over an ICE agent's selected pair, for the DTLS handshake
    /// and the traffic after it: DTLS datagrams the agent receives are queued here, and what DTLS sends goes out on the pair.
    /// </summary>
    public sealed class IceDatagramTransport : DatagramTransport, SharpSRTP.DTLS.IDatagramArrival
    {
        // RFC 8261 5: what fits a path with the IPv6 minimum MTU of 1280 bytes, after the IPv6 and UDP headers
        public const int Mtu = 1200;
        // the largest datagram accepted from the peer: larger than what we send, since a browser's SCTP packets are 1191 bytes
        // inside DTLS, up to what fits in an IPv4 Ethernet frame
        private const int MaxReceived = 1472;
        private const int MaxQueued = 64;

        private readonly IceAgent _agent;
        // buffers rented from ArrayPool<byte>.Shared and returned as they are read: previously every received datagram
        // allocated an array, a hundred thousand a second on a data channel. They hold ciphertext, so they are not cleared.
        private readonly BlockingCollection<(byte[] Buffer, int Length)> _received = new BlockingCollection<(byte[], int)>(MaxQueued);
        private volatile bool _closed;

        public IceDatagramTransport(IceAgent agent)
        {
            _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        }

        /// <summary>Whether a datagram is DTLS (RFC 7983 7).</summary>
        public static bool IsDtls(byte firstByte) => firstByte >= 20 && firstByte <= 63;

        /// <summary>Queues a DTLS datagram the agent received. It is copied, because the agent reuses its buffer afterwards.</summary>
        public void Enqueue(byte[] buffer, int offset, int count)
        {
            if (_closed)
                return;
            byte[] datagram = ArrayPool<byte>.Shared.Rent(Math.Max(count, 1));
            Buffer.BlockCopy(buffer, offset, datagram, 0, count);
            // if the handshake isn't reading, drop datagrams once the queue is full: DTLS retransmits what it misses
            bool queued = false;
            try
            {
                queued = _received.TryAdd((datagram, count));
            }
            catch (InvalidOperationException)
            {
                // closed while it arrived
            }
            if (!queued)
                ArrayPool<byte>.Shared.Return(datagram);
            else if (Volatile.Read(ref _waiter) != null)
                Interlocked.Exchange(ref _waiter, null)?.TrySetResult(true);
        }

        // the task of a handshake waiting for a datagram, completed when the next one is queued; null when nothing is waiting,
        // as after the handshake, so it adds no cost to datagrams then
        private TaskCompletionSource<bool> _waiter;

        /// <summary>For a handshake without a thread of its own (DoHandshakeAsync): completes when a datagram is queued, or when the wait times out.</summary>
        public Task<bool> WaitForDatagramAsync(int waitMillis)
        {
            if (_closed || _received.Count > 0)
                return Task.FromResult(!_closed);
            // run its continuation on the thread pool, not on the agent's thread that queued the datagram
            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _waiter, waiter);
            // in case one was queued between the check and setting the waiter
            if (_received.Count > 0 || _closed)
                waiter.TrySetResult(!_closed);
            return WaitAsync(waiter, waitMillis);
        }

        private async Task<bool> WaitAsync(TaskCompletionSource<bool> waiter, int waitMillis)
        {
            using var timeout = new CancellationTokenSource(waitMillis);
            using (timeout.Token.Register(() => waiter.TrySetResult(false)))
                return await waiter.Task.ConfigureAwait(false);
        }

        public int GetReceiveLimit() => MaxReceived;

        public int GetSendLimit() => Mtu;

        public int Receive(byte[] buf, int off, int len, int waitMillis) => Receive(buf.AsSpan(off, len), waitMillis);

        public int Receive(Span<byte> buffer, int waitMillis)
        {
            if (_closed)
                throw new TlsTimeoutException("The transport is closed.");
            try
            {
                if (!_received.TryTake(out var datagram, waitMillis))
                    return -1;
                int count = Math.Min(datagram.Length, buffer.Length);
                datagram.Buffer.AsSpan(0, count).CopyTo(buffer);
                ArrayPool<byte>.Shared.Return(datagram.Buffer);
                return count;
            }
            catch (ObjectDisposedException)
            {
                return -1;
            }
        }

        public void Send(byte[] buf, int off, int len)
        {
            if (len > GetSendLimit())
                throw new TlsFatalAlert(AlertDescription.internal_error);
            if (!_closed)
                _agent.Send(buf, off, len);
        }

        // sends the span in place: the agent sends over UDP without copying, and copies only when it must, for a relay or TCP
        public void Send(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > GetSendLimit())
                throw new TlsFatalAlert(AlertDescription.internal_error);
            if (!_closed)
                _agent.Send(buffer);
        }

        public void Close()
        {
            _closed = true;
            _received.CompleteAdding();
            Interlocked.Exchange(ref _waiter, null)?.TrySetResult(false);
        }
    }
}
