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
using System.Collections.Concurrent;

namespace SharpWebRTC
{
    /// <summary>
    /// The datagrams of DTLS (RFC 7983: of a first byte of 20 to 63) on an ICE agent's selected pair, for the DTLS handshake
    /// and what comes of it after: what the agent receives of them is queued here, and what DTLS sends goes on the pair.
    /// </summary>
    public sealed class IceDatagramTransport : DatagramTransport
    {
        // RFC 8261 5: what fits a path of an MTU of 1280 bytes of IPv6, of its headers and UDP's taken off
        public const int Mtu = 1200;
        // what is taken of the peer's: of a datagram larger than it sends, as a browser's SCTP of 1191 bytes in DTLS is, up to
        // what fits an Ethernet frame of IPv4
        private const int MaxReceived = 1472;
        private const int MaxQueued = 64;

        private readonly IceAgent _agent;
        private readonly BlockingCollection<byte[]> _received = new BlockingCollection<byte[]>(MaxQueued);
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
            byte[] datagram = new byte[count];
            Buffer.BlockCopy(buffer, offset, datagram, 0, count);
            // of a handshake that is not read, what is queued no further: DTLS retransmits what it misses
            try
            {
                _received.TryAdd(datagram);
            }
            catch (InvalidOperationException)
            {
                // closed as it came
            }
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
                if (!_received.TryTake(out byte[] datagram, waitMillis))
                    return -1;
                int count = Math.Min(datagram.Length, buffer.Length);
                datagram.AsSpan(0, count).CopyTo(buffer);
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

        public void Send(ReadOnlySpan<byte> buffer)
        {
            byte[] bytes = buffer.ToArray();
            Send(bytes, 0, bytes.Length);
        }

        public void Close()
        {
            _closed = true;
            _received.CompleteAdding();
        }
    }
}
