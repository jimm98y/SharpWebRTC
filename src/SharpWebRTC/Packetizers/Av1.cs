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
    /// The temporal units of a track of AV1 sent (the RTP payload format of AV1, v1.0): of the low overhead bitstream
    /// format, each OBU of its size field, as an encoder makes them. The OBUs go as OBU elements, of no size field, as many
    /// in a packet as fit, those larger in fragments; temporal delimiters, tile lists and padding are not sent. The last
    /// packet is marked; the first of a temporal unit of a sequence header has N, the start of a coded video sequence. Of
    /// one buffer reused: sending allocates nothing.
    /// </summary>
    public sealed class Av1Packetizer
    {
        /// <summary>
        /// The largest payload sent by default: of a datagram of 1200 bytes, room for the RTP header, its extensions, the
        /// SRTP tag, and what RTX and FEC wrap a packet in.
        /// </summary>
        public const int DefaultMaxPayload = 1100;

        private readonly PeerConnection _connection;
        private readonly MediaTrack _track;
        private readonly int _maxPayload;
        private readonly byte[] _packet;
        private int _length;
        // of the temporal unit sent: whether of a sequence header, and whether no packet of it was sent yet
        private bool _sequenceHeader, _first;

        /// <param name="maxPayload">The largest payload of a packet.</param>
        public Av1Packetizer(PeerConnection connection, MediaTrack track, int maxPayload = DefaultMaxPayload)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _track = track ?? throw new ArgumentNullException(nameof(track));
            if (maxPayload < 16)
                throw new ArgumentOutOfRangeException(nameof(maxPayload));
            _maxPayload = maxPayload;
            _packet = new byte[maxPayload];
        }

        /// <summary>Sends a temporal unit, its OBUs of the low overhead bitstream format, at its RTP timestamp, of the payload type given.</summary>
        /// <returns>False where a packet of it was not sent: see <see cref="PeerConnection.SendRtp(MediaTrack, ReadOnlySpan{byte}, uint, bool, int)"/>.</returns>
        public bool Send(ReadOnlySpan<byte> temporalUnit, uint timestamp, int payloadType)
        {
            bool sent = true;
            _sequenceHeader = false;
            for (int i = 0; Av1.NextObu(temporalUnit, ref i, out int type, out _, out _);)
                _sequenceHeader |= type == Av1.SequenceHeader;

            // the OBUs sent: of the last of them, the marker
            int last = -1;
            for (int i = 0; Av1.NextObu(temporalUnit, ref i, out int type, out int start, out _);)
                if (Sent(type))
                    last = start;

            _first = true;
            Begin();
            Span<byte> header = stackalloc byte[2];
            for (int i = 0; Av1.NextObu(temporalUnit, ref i, out int type, out int start, out int payload);)
            {
                if (!Sent(type))
                    continue;
                // the OBU element: its header, of no size field, then its payload
                var obu = temporalUnit.Slice(start, i - start);
                int headerLength = (obu[0] & 0x04) != 0 ? 2 : 1;
                if (obu.Length < headerLength)
                    continue; // of no whole header: not an OBU
                header[0] = (byte)(obu[0] & ~0x02);
                if (headerLength == 2)
                    header[1] = obu[1];
                var data = temporalUnit.Slice(payload, i - payload);
                sent &= Element(header.Slice(0, headerLength), data, timestamp, payloadType);
                if (start == last)
                    sent &= Flush(timestamp, payloadType, true, false);
            }
            return sent;
        }

        private static bool Sent(int type) => type != Av1.TemporalDelimiter && type != Av1.TileList && type != Av1.Padding;

        // a new packet: of its aggregation header, N of the temporal unit's first alone, Z and Y yet to be set
        private void Begin()
        {
            _packet[0] = (byte)(_first && _sequenceHeader ? 0x08 : 0);
            _length = 1;
        }

        // an OBU element, its header and its payload: in the packet as it is, or in fragments where it does not fit
        private bool Element(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, uint timestamp, int payloadType)
        {
            bool sent = true;
            int size = header.Length + data.Length;
            int offset = 0; // of the element, the bytes sent
            while (offset < size)
            {
                int room = _maxPayload - _length;
                int rest = size - offset;
                int count = Av1.Leb128Size(rest) + rest <= room ? rest : room - Av1.Leb128Size(room);
                if (count > 0 && Av1.Leb128Size(count) + count > room)
                    count--;
                if (count <= 0)
                {
                    // no room left here: the next packet
                    sent &= Flush(timestamp, payloadType, false, false);
                    Begin();
                    continue;
                }
                _length += Av1.WriteLeb128(_packet.AsSpan(_length), count);
                for (int k = 0; k < count; k++, offset++)
                    _packet[_length++] = offset < header.Length ? header[offset] : data[offset - header.Length];
                if (offset < size)
                {
                    // Y: the element goes on in the next packet, of Z
                    sent &= Flush(timestamp, payloadType, false, true);
                    Begin();
                    _packet[0] |= 0x80;
                }
            }
            return sent;
        }

        private bool Flush(uint timestamp, int payloadType, bool marker, bool fragmented)
        {
            if (_length <= 1)
                return true;
            if (fragmented)
                _packet[0] |= 0x40;
            _first = false;
            bool sent = _connection.SendRtp(_track, _packet.AsSpan(0, _length), timestamp, marker, payloadType);
            _length = 1;
            return sent;
        }
    }

    /// <summary>
    /// The temporal units of the packets of a track of AV1 (the RTP payload format of AV1, v1.0), of the low overhead
    /// bitstream format a decoder takes: a temporal delimiter first, then each OBU of its size field. One of a packet lost -
    /// a gap of sequence numbers, a marker missed, a fragment of no start - is dropped whole.
    /// </summary>
    public sealed class Av1Depacketizer
    {
        private readonly AccessUnitBuffer _unit = new AccessUnitBuffer();
        // an OBU element of fragments, put together: of no fragment pending, -1
        private byte[] _element = new byte[16 * 1024];
        private int _elementLength = -1;

        /// <summary>The last temporal unit made whole, its first <see cref="Length"/> bytes; reused for the next.</summary>
        public byte[] Buffer => _unit.Buffer;

        /// <summary>The bytes of the temporal unit in <see cref="Buffer"/>.</summary>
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
            var state = _unit.Begin(sequenceNumber, timestamp, out bool begun);
            if (begun)
                _elementLength = -1;
            if (payload.Length > 1)
            {
                byte aggregation = payload[0];
                bool z = (aggregation & 0x80) != 0, y = (aggregation & 0x40) != 0;
                int w = (aggregation >> 4) & 3;
                if (!z && _elementLength >= 0)
                {
                    // a fragment's end lost
                    _unit.Broken = true;
                    _elementLength = -1;
                }
                for (int i = 1, element = 0; i < payload.Length; element++)
                {
                    int size;
                    if (w != 0 && element == w - 1)
                    {
                        size = payload.Length - i;
                    }
                    else if (!Av1.ReadLeb128(payload, ref i, out size) || size > payload.Length - i)
                    {
                        _unit.Broken = true;
                        _elementLength = -1;
                        break;
                    }
                    var data = payload.Slice(i, size);
                    i += size;
                    bool continued = z && element == 0;
                    bool goesOn = y && i == payload.Length;
                    if (continued && _elementLength < 0)
                    {
                        // a fragment of no start: dropped
                        _unit.Broken = true;
                        continue;
                    }
                    if (continued || goesOn)
                    {
                        if (!continued)
                            _elementLength = 0;
                        if (_elementLength + data.Length > _element.Length)
                            Array.Resize(ref _element, Math.Max(_elementLength + data.Length, _element.Length * 2));
                        data.CopyTo(_element.AsSpan(_elementLength));
                        _elementLength += data.Length;
                        if (goesOn)
                            continue;
                        data = _element.AsSpan(0, _elementLength);
                        _elementLength = -1;
                    }
                    Append(data);
                }
            }
            if (marker && _elementLength >= 0)
            {
                // the last packet, of a fragment that was to go on
                _unit.Broken = true;
                _elementLength = -1;
            }
            return _unit.End(state, marker);
        }

        // an OBU element whole: of its size field, after a temporal delimiter at the temporal unit's start
        private void Append(ReadOnlySpan<byte> element)
        {
            if (element.Length == 0)
                return;
            int type = (element[0] >> 3) & 0x0F;
            if (type == Av1.TemporalDelimiter)
                return;
            if (_unit.Length == 0)
            {
                var delimiter = _unit.Reserve(2);
                delimiter[0] = Av1.TemporalDelimiter << 3 | 0x02;
                delimiter[1] = 0;
            }
            if ((element[0] & 0x02) != 0)
            {
                // of a size field already
                _unit.Append(element);
                return;
            }
            int headerLength = (element[0] & 0x04) != 0 ? 2 : 1;
            if (element.Length < headerLength)
            {
                _unit.Broken = true;
                return;
            }
            int payload = element.Length - headerLength;
            var span = _unit.Reserve(headerLength + Av1.Leb128Size(payload) + payload);
            span[0] = (byte)(element[0] | 0x02);
            if (headerLength == 2)
                span[1] = element[1];
            int size = Av1.WriteLeb128(span.Slice(headerLength), payload);
            element.Slice(headerLength).CopyTo(span.Slice(headerLength + size));
        }
    }

    internal static class Av1
    {
        internal const int SequenceHeader = 1;
        internal const int TemporalDelimiter = 2;
        internal const int TileList = 8;
        internal const int Padding = 15;

        /// <summary>
        /// The OBU at <paramref name="offset"/> of the low overhead bitstream format: its type, where it starts and where
        /// its payload does; the offset moved past it. Of an OBU of no size field, the rest of the data.
        /// </summary>
        internal static bool NextObu(ReadOnlySpan<byte> data, ref int offset, out int type, out int start, out int payload)
        {
            type = 0;
            start = payload = offset;
            if (offset >= data.Length)
                return false;
            byte header = data[offset];
            type = (header >> 3) & 0x0F;
            int i = offset + ((header & 0x04) != 0 ? 2 : 1);
            if (i > data.Length)
            {
                offset = data.Length;
                payload = data.Length;
                return true;
            }
            if ((header & 0x02) != 0)
            {
                if (!ReadLeb128(data, ref i, out int size) || size > data.Length - i)
                    size = data.Length - Math.Min(i, data.Length);
                payload = i;
                offset = Math.Min(i + size, data.Length);
            }
            else
            {
                payload = i;
                offset = data.Length;
            }
            return true;
        }

        internal static bool ReadLeb128(ReadOnlySpan<byte> data, ref int offset, out int value)
        {
            long v = 0;
            for (int i = 0; i < 8 && offset < data.Length; i++)
            {
                byte b = data[offset++];
                v |= (long)(b & 0x7F) << (i * 7);
                if ((b & 0x80) == 0)
                {
                    value = v > int.MaxValue ? int.MaxValue : (int)v;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        internal static int Leb128Size(int value)
        {
            int size = 1;
            while ((value >>= 7) != 0)
                size++;
            return size;
        }

        internal static int WriteLeb128(Span<byte> span, int value)
        {
            int i = 0;
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                span[i++] = value != 0 ? (byte)(b | 0x80) : b;
            }
            while (value != 0);
            return i;
        }
    }
}
