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

namespace SharpWebRTC
{
    /// <summary>
    /// The access units of a track of H.264 (RFC 6184) or H.265 (RFC 7798) sent: of Annex B, each NAL unit in a packet of its
    /// own, small ones together in one (STAP-A, AP) and large ones in fragments (FU-A, FU), the last packet marked. Packet
    /// mode 1 (non-interleaved), which every WebRTC endpoint takes. Of one buffer reused: sending allocates nothing.
    /// </summary>
    public sealed class H26xPacketizer
    {
        /// <summary>
        /// The largest payload sent by default: of a datagram of 1200 bytes, room for the RTP header, its extensions, the
        /// SRTP tag, and what RTX and FEC wrap a packet in.
        /// </summary>
        public const int DefaultMaxPayload = 1100;

        private readonly PeerConnection _connection;
        private readonly MediaTrack _track;
        private readonly bool _h265;
        private readonly int _maxPayload;
        private readonly byte[] _packet;
        // NAL units waiting to go together in one packet: where each is in the access unit
        private readonly int[] _pendingStart, _pendingLength;
        private int _pending, _pendingSize;

        /// <param name="codec">The codec's encoding name, as the rtpmap has it (<see cref="SDP.RtpFormat.Name"/>): "H264" or "H265", of any case.</param>
        /// <param name="maxPayload">The largest payload of a packet: of a NAL unit larger, fragments.</param>
        public H26xPacketizer(PeerConnection connection, MediaTrack track, string codec, int maxPayload = DefaultMaxPayload)
            : this(connection, track, H26x.IsH265(codec, nameof(codec)), maxPayload)
        {
        }

        /// <param name="h265">H.265 where true, H.264 where false.</param>
        /// <param name="maxPayload">The largest payload of a packet: of a NAL unit larger, fragments.</param>
        public H26xPacketizer(PeerConnection connection, MediaTrack track, bool h265, int maxPayload = DefaultMaxPayload)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _track = track ?? throw new ArgumentNullException(nameof(track));
            if (maxPayload < 16)
                throw new ArgumentOutOfRangeException(nameof(maxPayload));
            _h265 = h265;
            _maxPayload = maxPayload;
            _packet = new byte[maxPayload];
            // of an aggregate, each NAL unit at least a byte and its size of 2: no more of them than this
            _pendingStart = new int[maxPayload / 3 + 1];
            _pendingLength = new int[maxPayload / 3 + 1];
        }

        /// <summary>Sends an access unit of Annex B, of its start codes of 3 or 4 bytes, at its RTP timestamp, of the payload type given.</summary>
        /// <returns>False where a packet of it was not sent: see <see cref="PeerConnection.SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>.</returns>
        public bool Send(ReadOnlySpan<byte> accessUnit, uint timestamp, int payloadType)
        {
            bool sent = true;
            _pending = 0;
            int start = H26x.NextStartCode(accessUnit, 0, out int code);
            if (start < 0 && accessUnit.Length > 0)
                (start, code) = (0, 0); // of no start code, one NAL unit
            while (start >= 0)
            {
                int next = H26x.NextStartCode(accessUnit, start + code, out int nextCode);
                int nalStart = start + code, nalLength = (next < 0 ? accessUnit.Length : next) - nalStart;
                bool last = next < 0;
                int header = _h265 ? 2 : 1;
                // of less than its header, no NAL unit: skipped
                if (nalLength >= header)
                {
                    // an aggregate's header, then each NAL unit of its size of 2 bytes
                    if (_pending > 0 && _pendingSize + 2 + nalLength > _maxPayload)
                        sent &= Flush(accessUnit, timestamp, payloadType, false);
                    if (header + 2 + nalLength <= _maxPayload)
                    {
                        if (_pending == 0)
                            _pendingSize = header;
                        _pendingStart[_pending] = nalStart;
                        _pendingLength[_pending++] = nalLength;
                        _pendingSize += 2 + nalLength;
                        if (last)
                            sent &= Flush(accessUnit, timestamp, payloadType, true);
                    }
                    else
                    {
                        sent &= Flush(accessUnit, timestamp, payloadType, false);
                        sent &= Fragment(accessUnit.Slice(nalStart, nalLength), timestamp, payloadType, last);
                    }
                }
                else if (last)
                {
                    sent &= Flush(accessUnit, timestamp, payloadType, true);
                }
                start = next;
                code = nextCode;
            }
            return sent;
        }

        // the NAL units waiting: one alone as it is, more in an aggregate
        private bool Flush(ReadOnlySpan<byte> accessUnit, uint timestamp, int payloadType, bool marker)
        {
            int count = _pending;
            _pending = 0;
            if (count == 0)
                return true;
            if (count == 1)
                return _connection.SendRtp(_track, accessUnit.Slice(_pendingStart[0], _pendingLength[0]), timestamp, marker, payloadType);

            var packet = _packet.AsSpan();
            int length;
            if (_h265)
            {
                // F of any, the lowest layer and temporal id of them all, of type 48 (RFC 7798 4.4.2)
                int f = 0, layer = 63, tid = 7;
                for (int i = 0; i < count; i++)
                {
                    var nal = accessUnit.Slice(_pendingStart[i]);
                    f |= nal[0] & 0x80;
                    layer = Math.Min(layer, ((nal[0] & 1) << 5) | (nal[1] >> 3));
                    tid = Math.Min(tid, nal[1] & 7);
                }
                packet[0] = (byte)(f | (48 << 1) | (layer >> 5));
                packet[1] = (byte)(((layer & 0x1F) << 3) | tid);
                length = 2;
            }
            else
            {
                // F of any, the highest NRI of them, of type 24 (RFC 6184 5.7.1)
                int f = 0, nri = 0;
                for (int i = 0; i < count; i++)
                {
                    byte nal = accessUnit[_pendingStart[i]];
                    f |= nal & 0x80;
                    nri = Math.Max(nri, nal & 0x60);
                }
                packet[0] = (byte)(f | nri | 24);
                length = 1;
            }
            for (int i = 0; i < count; i++)
            {
                packet[length++] = (byte)(_pendingLength[i] >> 8);
                packet[length++] = (byte)_pendingLength[i];
                accessUnit.Slice(_pendingStart[i], _pendingLength[i]).CopyTo(packet.Slice(length));
                length += _pendingLength[i];
            }
            return _connection.SendRtp(_track, packet.Slice(0, length), timestamp, marker, payloadType);
        }

        // a NAL unit larger than a packet: its header in the fragments' own, its type in each fragment's header (RFC 6184 5.8, RFC 7798 4.4.3)
        private bool Fragment(ReadOnlySpan<byte> nal, uint timestamp, int payloadType, bool last)
        {
            var packet = _packet.AsSpan();
            int header = _h265 ? 2 : 1;
            int type = _h265 ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
            if (_h265)
            {
                packet[0] = (byte)((nal[0] & 0x81) | (49 << 1));
                packet[1] = nal[1];
            }
            else
            {
                packet[0] = (byte)((nal[0] & 0xE0) | 28);
            }
            bool sent = true;
            for (int offset = header; offset < nal.Length;)
            {
                int size = Math.Min(_maxPayload - header - 1, nal.Length - offset);
                bool end = offset + size == nal.Length;
                packet[header] = (byte)(type | (offset == header ? 0x80 : 0) | (end ? 0x40 : 0));
                nal.Slice(offset, size).CopyTo(packet.Slice(header + 1));
                offset += size;
                sent &= _connection.SendRtp(_track, packet.Slice(0, header + 1 + size), timestamp, last && end, payloadType);
            }
            return sent;
        }
    }

    /// <summary>
    /// What a depacketizer made of a packet: <see cref="H26xDepacketizer"/>, <see cref="Av1Depacketizer"/>,
    /// <see cref="Vp9Depacketizer"/>.
    /// </summary>
    public enum AccessUnitState
    {
        /// <summary>Of an access unit not yet whole.</summary>
        Incomplete,
        /// <summary>An access unit whole: in the depacketizer's Buffer, of its Length bytes.</summary>
        Complete,
        /// <summary>
        /// An access unit dropped, a packet of it lost: the pictures after it may refer to it, so ask for a key frame
        /// (<see cref="PeerConnection.RequestKeyFrame"/>).
        /// </summary>
        Lost,
    }

    /// <summary>
    /// The access units of the packets of a track of H.264 (RFC 6184) or H.265 (RFC 7798), as Annex B of start codes of 4
    /// bytes: of single NAL units, aggregates (STAP-A, AP) and fragments (FU-A, FU), of packets in order. One of a packet
    /// lost - a gap of sequence numbers, a marker missed - is dropped whole.
    /// </summary>
    public sealed class H26xDepacketizer
    {
        private readonly bool _h265;
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();

        /// <param name="codec">The codec's encoding name, as the rtpmap has it (<see cref="SDP.RtpFormat.Name"/>): "H264" or "H265", of any case.</param>
        public H26xDepacketizer(string codec) => _h265 = H26x.IsH265(codec, nameof(codec));

        /// <param name="h265">H.265 where true, H.264 where false.</param>
        public H26xDepacketizer(bool h265) => _h265 = h265;

        /// <summary>The last access unit made whole, its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The bytes of the access unit in <see cref="Buffer"/>.</summary>
        public int Length => _unit.Length;

        /// <summary>A packet received, of its payload.</summary>
        public AccessUnitState Add(RtpPacketEventArgs packet)
        {
            if (packet == null)
                throw new ArgumentNullException(nameof(packet));
            return Add(new ReadOnlySpan<byte>(packet.Buffer, packet.PayloadOffset, packet.PayloadCount), packet.SequenceNumber, packet.Timestamp, packet.Marker);
        }

        /// <summary>A packet's payload, of its sequence number, timestamp and marker.</summary>
        public AccessUnitState Add(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker)
        {
            var state = _unit.Begin(sequenceNumber, timestamp, out _);
            int header = _h265 ? 2 : 1;
            if (payload.Length > header)
            {
                int type = _h265 ? (payload[0] >> 1) & 0x3F : payload[0] & 0x1F;
                if (type == (_h265 ? 48 : 24))
                {
                    // an aggregate: NAL units, each of its size in front of it
                    for (int i = header; i + 2 <= payload.Length;)
                    {
                        int size = (payload[i] << 8) | payload[i + 1];
                        if (size == 0 || i + 2 + size > payload.Length)
                        {
                            _unit.Broken = true;
                            break;
                        }
                        Append(payload.Slice(i + 2, size), true);
                        i += 2 + size;
                    }
                }
                else if (type == (_h265 ? 49 : 28))
                {
                    byte fu = payload[header];
                    if ((fu & 0x80) != 0)
                    {
                        Span<byte> nalHeader = stackalloc byte[2];
                        if (_h265)
                        {
                            nalHeader[0] = (byte)((payload[0] & 0x81) | ((fu & 0x3F) << 1));
                            nalHeader[1] = payload[1];
                        }
                        else
                        {
                            nalHeader[0] = (byte)((payload[0] & 0xE0) | (fu & 0x1F));
                        }
                        Append(nalHeader.Slice(0, header), true);
                    }
                    Append(payload.Slice(header + 1), false);
                }
                else
                {
                    Append(payload, true);
                }
            }
            return _unit.End(state, marker);
        }

        private void Append(ReadOnlySpan<byte> data, bool startCode)
        {
            var span = _unit.Reserve(data.Length + (startCode ? 4 : 0));
            if (startCode)
            {
                span[0] = span[1] = span[2] = 0;
                span[3] = 1;
                span = span.Slice(4);
            }
            data.CopyTo(span);
        }
    }

    /// <summary>
    /// The access unit a depacketizer puts together, of packets in order: one of a timestamp each, whole of its marker; of a
    /// gap of sequence numbers, or of the next timestamp before the marker, dropped.
    /// </summary>
    internal sealed class AccessUnitBuffer
    {
        private bool _open, _started;
        private ushort _sequence;
        private uint _timestamp;

        internal byte[] Buffer = new byte[64 * 1024];
        internal int Length;
        /// <summary>Of a packet lost or one not understood: the access unit to be dropped at its marker.</summary>
        internal bool Broken;

        /// <summary>A packet come: of a new access unit, the buffer emptied, <paramref name="begun"/>.</summary>
        /// <returns><see cref="AccessUnitState.Lost"/> where the last access unit's marker never came.</returns>
        internal AccessUnitState Begin(ushort sequenceNumber, uint timestamp, out bool begun)
        {
            var state = AccessUnitState.Incomplete;
            bool gap = _started && sequenceNumber != (ushort)(_sequence + 1);
            if (_open && timestamp != _timestamp)
            {
                // the next access unit before the last one's marker: the last one dropped
                state = AccessUnitState.Lost;
                _open = false;
            }
            begun = !_open;
            if (begun)
            {
                Length = 0;
                Broken = false;
                _open = true;
            }
            Broken |= gap;
            _started = true;
            _sequence = sequenceNumber;
            _timestamp = timestamp;
            return state;
        }

        /// <summary>The packet's content added: of its marker, the access unit whole, or dropped.</summary>
        internal AccessUnitState End(AccessUnitState state, bool marker)
        {
            if (!marker)
                return state;
            _open = false;
            return Broken || Length == 0 ? AccessUnitState.Lost : AccessUnitState.Complete;
        }

        /// <summary>The next <paramref name="count"/> bytes of the access unit, to be written.</summary>
        internal Span<byte> Reserve(int count)
        {
            if (Length + count > Buffer.Length)
                Array.Resize(ref Buffer, Math.Max(Length + count, Buffer.Length * 2));
            var span = Buffer.AsSpan(Length, count);
            Length += count;
            return span;
        }

        internal void Append(ReadOnlySpan<byte> data) => data.CopyTo(Reserve(data.Length));
    }

    internal static class H26x
    {
        /// <summary>Of an encoding name, "H264" or "H265" of any case, whether H.265; of any other, an exception.</summary>
        internal static bool IsH265(string codec, string paramName)
        {
            if (codec == null)
                throw new ArgumentNullException(paramName);
            if (string.Equals(codec, "H265", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(codec, "H264", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new ArgumentException($"Not H.264 or H.265: {codec}", paramName);
        }

        /// <summary>The next start code at or after <paramref name="from"/>, of 3 bytes or 4, or -1.</summary>
        internal static int NextStartCode(ReadOnlySpan<byte> data, int from, out int length)
        {
            for (int i = from; i + 2 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0)
                    continue;
                if (data[i + 2] == 1)
                {
                    length = 3;
                    return i;
                }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    length = 4;
                    return i;
                }
            }
            length = 0;
            return -1;
        }
    }
}
