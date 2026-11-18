using SharpH26X;
using SharpWebRTC;

namespace Samples
{
    /// <summary>
    /// H.264 (RFC 6184) and H.265 (RFC 7798) over RTP: an access unit of Annex B sent as its NAL units, each in a packet of its
    /// own or in fragments (FU-A, FU), and put together again on receipt, of single NAL units, aggregates and fragments.
    /// </summary>
    public static class H26x
    {
        public const int MaxPayload = 1150;

        /// <summary>Sends an access unit of Annex B, its last packet marked.</summary>
        public static void Send(PeerConnection pc, MediaTrack track, ReadOnlySpan<byte> au, uint timestamp, int payloadType, bool h265)
        {
            Span<byte> packet = stackalloc byte[MaxPayload];
            int header = h265 ? 2 : 1;
            int start = NextNal(au, 0, out int code);
            while (start >= 0)
            {
                int next = NextNal(au, start + code, out int nextCode);
                var nal = au.Slice(start + code, (next < 0 ? au.Length : next) - start - code);
                bool last = next < 0;
                if (nal.Length <= MaxPayload)
                {
                    pc.SendRtp(track, nal, timestamp, last, payloadType);
                }
                else
                {
                    // the NAL unit's header in the fragments' own, its type in each fragment's header
                    int type = h265 ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
                    if (h265) { packet[0] = (byte)((nal[0] & 0x81) | (49 << 1)); packet[1] = nal[1]; }
                    else packet[0] = (byte)((nal[0] & 0xE0) | 28);
                    for (int offset = header; offset < nal.Length;)
                    {
                        int size = Math.Min(MaxPayload - header - 1, nal.Length - offset);
                        packet[header] = (byte)(type | (offset == header ? 0x80 : 0) | (offset + size == nal.Length ? 0x40 : 0));
                        nal.Slice(offset, size).CopyTo(packet.Slice(header + 1));
                        offset += size;
                        pc.SendRtp(track, packet.Slice(0, header + 1 + size), timestamp, last && offset == nal.Length, payloadType);
                    }
                }
                start = next;
                code = nextCode;
            }
        }

        // the next start code at or after from: 00 00 01 or 00 00 00 01
        private static int NextNal(ReadOnlySpan<byte> au, int from, out int code)
        {
            for (int i = from; i + 2 < au.Length; i++)
            {
                if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1) { code = 3; return i; }
                if (i + 3 < au.Length && au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 0 && au[i + 3] == 1) { code = 4; return i; }
            }
            code = 0;
            return -1;
        }

        /// <summary>The picture's size of an access unit with an SPS; false of one without.</summary>
        public static bool TryGetSize(ReadOnlySpan<byte> au, bool h265, out uint width, out uint height)
        {
            width = height = 0;
            for (int start = NextNal(au, 0, out int code); start >= 0;)
            {
                int next = NextNal(au, start + code, out int nextCode);
                var nal = au.Slice(start + code, (next < 0 ? au.Length : next) - start - code).ToArray();
                if (nal.Length > 0 && (h265 ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F) == (h265 ? 33 : 7))
                {
                    using var stream = new ItuStream(new MemoryStream(nal));
                    if (h265)
                    {
                        var context = new SharpH265.H265Context { NalHeader = new SharpH265.NalUnit((uint)nal.Length) };
                        context.NalHeader.Read(context, stream);
                        context.SeqParameterSetRbsp = new SharpH265.SeqParameterSetRbsp();
                        context.SeqParameterSetRbsp.Read(context, stream);
                        (width, height) = SharpH265.H265Extensions.CalculateDimensions(context.SeqParameterSetRbsp);
                    }
                    else
                    {
                        var context = new SharpH264.H264Context { NalHeader = new SharpH264.NalUnit((uint)nal.Length) };
                        context.NalHeader.Read(context, stream);
                        context.SeqParameterSetRbsp = new SharpH264.SeqParameterSetRbsp();
                        context.SeqParameterSetRbsp.Read(context, stream);
                        (width, height) = SharpH264.H264Extensions.CalculateDimensions(context.SeqParameterSetRbsp);
                    }
                    return true;
                }
                start = next;
                code = nextCode;
            }
            return false;
        }
    }

    /// <summary>The access units of the packets of a stream of H.264 or H.265, as Annex B; none of a packet lost.</summary>
    public sealed class H26xDepacketizer
    {
        private readonly bool _h265;
        private byte[] _buffer = new byte[1 << 20];
        private int _length;
        private bool _broken, _done, _hasSequence;
        private ushort _sequence;
        private uint _timestamp;

        public H26xDepacketizer(bool h265) => _h265 = h265;

        public byte[] Buffer => _buffer;

        /// <summary>Adds a packet: true once it completes an access unit, in <see cref="Buffer"/>, of its length.</summary>
        public bool Add(RtpPacketEventArgs e, out int length)
        {
            length = 0;
            if (_done || (_hasSequence && e.Timestamp != _timestamp))
            {
                // the next access unit; of the last one's marker lost, the last one dropped
                _broken = !_done;
                _done = false;
                _length = 0;
            }
            if (_hasSequence && e.SequenceNumber != (ushort)(_sequence + 1))
                _broken = true;
            _hasSequence = true;
            _sequence = e.SequenceNumber;
            _timestamp = e.Timestamp;

            var p = new ReadOnlySpan<byte>(e.Buffer, e.PayloadOffset, e.PayloadCount);
            int header = _h265 ? 2 : 1;
            if (p.Length > header)
            {
                int type = _h265 ? (p[0] >> 1) & 0x3F : p[0] & 0x1F;
                if (type == (_h265 ? 48 : 24))
                {
                    // an aggregate: NAL units, each of its size in front of it
                    for (int i = header; i + 2 <= p.Length;)
                    {
                        int size = (p[i] << 8) | p[i + 1];
                        Append(p.Slice(i + 2, Math.Min(size, p.Length - i - 2)), true);
                        i += 2 + size;
                    }
                }
                else if (type == (_h265 ? 49 : 28))
                {
                    byte fu = p[header];
                    if ((fu & 0x80) != 0)
                    {
                        Span<byte> nalHeader = stackalloc byte[2];
                        if (_h265) { nalHeader[0] = (byte)((p[0] & 0x81) | ((fu & 0x3F) << 1)); nalHeader[1] = p[1]; }
                        else nalHeader[0] = (byte)((p[0] & 0xE0) | (fu & 0x1F));
                        Append(nalHeader.Slice(0, header), true);
                    }
                    Append(p.Slice(header + 1), false);
                }
                else
                {
                    Append(p, true);
                }
            }

            if (!e.Marker)
                return false;
            _done = true;
            bool complete = !_broken && _length > 0;
            _broken = false;
            length = _length;
            return complete;
        }

        private void Append(ReadOnlySpan<byte> data, bool startCode)
        {
            if (_length + data.Length + 4 > _buffer.Length)
                Array.Resize(ref _buffer, _buffer.Length * 2);
            if (startCode)
            {
                _buffer[_length++] = 0; _buffer[_length++] = 0; _buffer[_length++] = 0; _buffer[_length++] = 1;
            }
            data.CopyTo(_buffer.AsSpan(_length));
            _length += data.Length;
        }
    }
}
