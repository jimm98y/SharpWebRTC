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
    /// The datagrams of DTLS (RFC 7983: of a first byte of 20 to 63) on an ICE agent's selected pair, for the DTLS handshake
    /// and what comes of it after: what the agent receives of them is queued here, and what DTLS sends goes on the pair.
    /// </summary>
    public sealed class IceDatagramTransport : DatagramTransport, SharpSRTP.DTLS.IDatagramArrival
    {
        // RFC 8261 5: what fits a path of an MTU of 1280 bytes of IPv6, of its headers and UDP's taken off
        public const int Mtu = 1200;
        // what is taken of the peer's: of a datagram larger than it sends, as a browser's SCTP of 1191 bytes in DTLS is, up to
        // what fits an Ethernet frame of IPv4
        private const int MaxReceived = 1472;
        private const int MaxQueued = 64;

        private readonly IceAgent _agent;
        // of buffers of ArrayPool<byte>.Shared, back to it as they are read: an array of each was of every datagram received,
        // of a data channel's a hundred thousand a second. Of ciphertext, so not cleared.
        private readonly BlockingCollection<(byte[] Buffer, int Length)> _received = new BlockingCollection<(byte[], int)>(MaxQueued);
        private volatile bool _closed;

        public IceDatagramTransport(IceAgent agent)
        {
            _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        }

        /// <summary>Whether a datagram is of DTLS (RFC 7983 7).</summary>
        public static bool IsDtls(byte firstByte) => firstByte >= 20 && firstByte <= 63;

        /// <summary>A datagram of DTLS the agent received: copied, as the agent's buffer is its own again after.</summary>
        public void Enqueue(byte[] buffer, int offset, int count)
        {
            if (_closed)
                return;
            byte[] datagram = ArrayPool<byte>.Shared.Rent(Math.Max(count, 1));
            Buffer.BlockCopy(buffer, offset, datagram, 0, count);
            // of a handshake that is not read, what is queued no further: DTLS retransmits what it misses
            bool queued = false;
            try
            {
                queued = _received.TryAdd((datagram, count));
            }
            catch (InvalidOperationException)
            {
                // closed as it came
            }
            if (!queued)
                ArrayPool<byte>.Shared.Return(datagram);
            else if (Volatile.Read(ref _waiter) != null)
                Interlocked.Exchange(ref _waiter, null)?.TrySetResult(true);
        }

        // of a handshake awaiting a datagram: its task, completed of the next queued; null of none waiting, as after the
        // handshake, so a datagram costs nothing of it then
        private TaskCompletionSource<bool> _waiter;

        /// <summary>Of a handshake of no thread of its own (DoHandshakeAsync): completes as a datagram is queued, or after the wait.</summary>
        public Task<bool> WaitForDatagramAsync(int waitMillis)
        {
            if (_closed || _received.Count > 0)
                return Task.FromResult(!_closed);
            // its continuation of the pool's, not of the agent's thread that queued the datagram
            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _waiter, waiter);
            // of one queued between the look and the waiter set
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

        // of the span where it is: the agent sends of UDP of no copy, and copies what it must of a relay or of TCP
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
