using SharpMediaFoundationInterop.Codecs;
using SharpWebRTC;

namespace Samples
{
    /// <summary>
    /// The codecs of video the samples send and receive - H.264, H.265, AV1, VP9 - of their encoding names, as the rtpmap
    /// has them: the codec of the encoder and decoder, and the picture size a key frame gives.
    /// </summary>
    public static class VideoCodecs
    {
        public static readonly string[] Names = { "H264", "H265", "AV1", "VP9" };

        public static bool IsSupported(string name) => name != null && Names.Contains(name, StringComparer.OrdinalIgnoreCase);

        public static VideoCodec Of(string name) => name.ToUpperInvariant() switch
        {
            "H264" => VideoCodec.H264,
            "H265" => VideoCodec.H265,
            "AV1" => VideoCodec.AV1,
            "VP9" => VideoCodec.VP9,
            _ => throw new ArgumentException($"Not a codec of the samples: {name}", nameof(name)),
        };

        /// <summary>
        /// The picture's size of an access unit that gives it: of H.264 and H.265 one of an SPS, of AV1 one of a sequence
        /// header, of VP9 a key frame. False of one that does not.
        /// </summary>
        public static bool TryGetSize(string name, ReadOnlySpan<byte> au, out uint width, out uint height) => Of(name) switch
        {
            VideoCodec.H264 => H26x.TryGetSize(au, false, out width, out height),
            VideoCodec.H265 => H26x.TryGetSize(au, true, out width, out height),
            VideoCodec.AV1 => TryGetAv1Size(au, out width, out height),
            _ => TryGetVp9Size(au, out width, out height),
        };

        // the largest frame of a sequence header OBU (AV1 5.5)
        private static bool TryGetAv1Size(ReadOnlySpan<byte> tu, out uint width, out uint height)
        {
            width = height = 0;
            for (int i = 0; i < tu.Length;)
            {
                byte header = tu[i];
                int type = (header >> 3) & 0x0F;
                int start = i + ((header & 0x04) != 0 ? 2 : 1);
                int end = tu.Length;
                if ((header & 0x02) != 0)
                {
                    int size = 0;
                    for (int k = 0; k < 8 && start < tu.Length; k++)
                    {
                        byte b = tu[start++];
                        size |= (b & 0x7F) << (k * 7);
                        if ((b & 0x80) == 0)
                            break;
                    }
                    end = Math.Min(start + size, tu.Length);
                }
                if (type == 1 && start < end)
                {
                    var bits = new Bits(tu.Slice(start, end - start));
                    bits.Read(3); // seq_profile
                    bits.Read(1); // still_picture
                    if (bits.Read(1) != 0) // reduced_still_picture_header
                    {
                        bits.Read(5);
                    }
                    else
                    {
                        bool decoderModel = false;
                        if (bits.Read(1) != 0) // timing_info_present_flag
                        {
                            bits.Read(32);
                            bits.Read(32);
                            if (bits.Read(1) != 0) // equal_picture_interval
                                bits.Uvlc();
                            decoderModel = bits.Read(1) != 0;
                        }
                        int delayLength = 0;
                        if (decoderModel)
                        {
                            delayLength = (int)bits.Read(5) + 1;
                            bits.Read(32);
                            bits.Read(10);
                        }
                        bool initialDisplayDelay = bits.Read(1) != 0;
                        int points = (int)bits.Read(5) + 1;
                        for (int p = 0; p < points; p++)
                        {
                            bits.Read(12); // operating_point_idc
                            if (bits.Read(5) > 7) // seq_level_idx
                                bits.Read(1);
                            if (decoderModel && bits.Read(1) != 0)
                            {
                                bits.Read(delayLength);
                                bits.Read(delayLength);
                                bits.Read(1);
                            }
                            if (initialDisplayDelay && bits.Read(1) != 0)
                                bits.Read(4);
                        }
                    }
                    int widthBits = (int)bits.Read(4) + 1, heightBits = (int)bits.Read(4) + 1;
                    width = bits.Read(widthBits) + 1;
                    height = bits.Read(heightBits) + 1;
                    return bits.Ok;
                }
                i = end;
            }
            return false;
        }

        // the size of a key frame's uncompressed header (VP9 6.2): of a superframe, its first frame's
        private static bool TryGetVp9Size(ReadOnlySpan<byte> frame, out uint width, out uint height)
        {
            width = height = 0;
            var bits = new Bits(frame);
            if (bits.Read(2) != 2)
                return false;
            uint profile = bits.Read(1) | (bits.Read(1) << 1);
            if (profile == 3)
                bits.Read(1);
            if (bits.Read(1) != 0 || bits.Read(1) != 0) // show_existing_frame, or not a key frame
                return false;
            bits.Read(2);
            if (bits.Read(24) != 0x498342)
                return false;
            if (profile >= 2)
                bits.Read(1);
            if (bits.Read(3) != 7)
            {
                bits.Read(1);
                if (profile == 1 || profile == 3)
                    bits.Read(3);
            }
            else if (profile == 1 || profile == 3)
            {
                bits.Read(1);
            }
            width = bits.Read(16) + 1;
            height = bits.Read(16) + 1;
            return bits.Ok;
        }

        private ref struct Bits
        {
            private readonly ReadOnlySpan<byte> _data;
            private int _bit;

            public Bits(ReadOnlySpan<byte> data)
            {
                _data = data;
                _bit = 0;
            }

            public bool Ok => _bit <= _data.Length * 8;

            public uint Read(int count)
            {
                uint value = 0;
                for (int k = 0; k < count; k++, _bit++)
                    value = (value << 1) | (uint)(_bit < _data.Length * 8 ? (_data[_bit >> 3] >> (7 - (_bit & 7))) & 1 : 0);
                return value;
            }

            public uint Uvlc()
            {
                int zeros = 0;
                while (Read(1) == 0 && Ok && zeros < 32)
                    zeros++;
                return zeros >= 32 ? uint.MaxValue : Read(zeros) + (1u << zeros) - 1;
            }
        }
    }

    /// <summary>The access units of a track sent, of its codec's packetizer: SharpWebRTC's H26x, AV1 or VP9 one.</summary>
    public sealed class VideoPacketizer
    {
        private readonly H26xPacketizer _h26x;
        private readonly Av1Packetizer _av1;
        private readonly Vp9Packetizer _vp9;

        public VideoPacketizer(PeerConnection pc, MediaTrack track, string codec)
        {
            Codec = codec;
            switch (VideoCodecs.Of(codec))
            {
                case VideoCodec.AV1: _av1 = new Av1Packetizer(pc, track); break;
                case VideoCodec.VP9: _vp9 = new Vp9Packetizer(pc, track); break;
                default: _h26x = new H26xPacketizer(pc, track, codec); break;
            }
        }

        public string Codec { get; }

        /// <summary>An access unit - Annex B of H.264 or H.265, a temporal unit of AV1, a frame of VP9 - sent at its RTP timestamp.</summary>
        public bool Send(ReadOnlySpan<byte> au, uint timestamp, int payloadType) =>
            _h26x != null ? _h26x.Send(au, timestamp, payloadType)
            : _av1 != null ? _av1.Send(au, timestamp, payloadType)
            : _vp9.Send(au, timestamp, payloadType);
    }

    /// <summary>The access units of a track's packets, of its codec's depacketizer: SharpWebRTC's H26x, AV1 or VP9 one.</summary>
    public sealed class VideoDepacketizer
    {
        private readonly H26xDepacketizer _h26x;
        private readonly Av1Depacketizer _av1;
        private readonly Vp9Depacketizer _vp9;

        public VideoDepacketizer(string codec)
        {
            Codec = codec;
            switch (VideoCodecs.Of(codec))
            {
                case VideoCodec.AV1: _av1 = new Av1Depacketizer(); break;
                case VideoCodec.VP9: _vp9 = new Vp9Depacketizer(); break;
                default: _h26x = new H26xDepacketizer(codec); break;
            }
        }

        public string Codec { get; }

        public byte[] Buffer => _h26x?.Buffer ?? _av1?.Buffer ?? _vp9.Buffer;

        public int Length => _h26x?.Length ?? _av1?.Length ?? _vp9.Length;

        public AccessUnitState Add(RtpPacketEventArgs packet) =>
            _h26x != null ? _h26x.Add(packet) : _av1 != null ? _av1.Add(packet) : _vp9.Add(packet);
    }
}
