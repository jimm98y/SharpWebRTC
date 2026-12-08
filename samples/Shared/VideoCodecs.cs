using SharpMediaFoundationInterop.Codecs;
using SharpRTP;
using SharpWebRTC;
using SharpWebRTC.SDP;

namespace Samples
{
    /// <summary>The picture's size of an access unit that gives it - of an SPS, a sequence header, a key frame; false of one that does not.</summary>
    public delegate bool FrameSizeReader(ReadOnlySpan<byte> au, out uint width, out uint height);

    /// <summary>
    /// A codec of video of the samples: its encoder and decoder, the picture size of its access units, and - of a codec
    /// SharpWebRTC has none of, or of one of its own in place of SharpWebRTC's - its packetizer and depacketizer.
    /// </summary>
    public sealed class VideoCodecInfo
    {
        public VideoCodecInfo(VideoCodec codec, FrameSizeReader tryGetSize, Func<RtpFormat, IRTPPacketizer> packetizer = null, Func<RtpFormat, IRTPDepacketizer> depacketizer = null)
        {
            Codec = codec;
            TryGetSize = tryGetSize ?? throw new ArgumentNullException(nameof(tryGetSize));
            Packetizer = packetizer;
            Depacketizer = depacketizer;
        }

        public VideoCodec Codec { get; }
        public FrameSizeReader TryGetSize { get; }

        /// <summary>Of none, SharpWebRTC's of the codec's name.</summary>
        public Func<RtpFormat, IRTPPacketizer> Packetizer { get; }

        /// <summary>Of none, SharpWebRTC's of the codec's name.</summary>
        public Func<RtpFormat, IRTPDepacketizer> Depacketizer { get; }
    }

    /// <summary>
    /// The codecs of video the samples send and receive, of their encoding names as the rtpmap has them, of any case: at
    /// first H.264, H.265, AV1 and VP9. Another is added - or one replaced - of <see cref="Register"/>, before the peer
    /// connections are made of <see cref="Peers.Create"/>, which take its packetizer, its depacketizer and its format.
    /// </summary>
    public static class VideoCodecs
    {
        private static readonly Dictionary<string, VideoCodecInfo> _codecs = new Dictionary<string, VideoCodecInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["H264"] = new VideoCodecInfo(VideoCodec.H264, (ReadOnlySpan<byte> au, out uint width, out uint height) => H26x.TryGetSize(au, false, out width, out height)),
            ["H265"] = new VideoCodecInfo(VideoCodec.H265, (ReadOnlySpan<byte> au, out uint width, out uint height) => H26x.TryGetSize(au, true, out width, out height)),
            ["AV1"] = new VideoCodecInfo(VideoCodec.AV1, TryGetAv1Size),
            ["VP9"] = new VideoCodecInfo(VideoCodec.VP9, TryGetVp9Size),
        };

        /// <summary>The codecs, of their encoding names.</summary>
        public static IReadOnlyDictionary<string, VideoCodecInfo> Codecs => _codecs;

        /// <summary>A codec added, or the one of its name replaced: of the encoding name of its rtpmap.</summary>
        public static void Register(string name, VideoCodecInfo codec) => _codecs[name ?? throw new ArgumentNullException(nameof(name))] = codec ?? throw new ArgumentNullException(nameof(codec));

        public static bool IsSupported(string name) => name != null && _codecs.ContainsKey(name);

        public static VideoCodec Of(string name) =>
            name != null && _codecs.TryGetValue(name, out var codec) ? codec.Codec : throw new ArgumentException($"Not a codec of the samples: {name}", nameof(name));

        /// <summary>
        /// The picture's size of an access unit that gives it: of H.264 and H.265 one of an SPS, of AV1 one of a sequence
        /// header, of VP9 a key frame. False of one that does not.
        /// </summary>
        public static bool TryGetSize(string name, ReadOnlySpan<byte> au, out uint width, out uint height)
        {
            if (name != null && _codecs.TryGetValue(name, out var codec))
                return codec.TryGetSize(au, out width, out height);
            width = height = 0;
            return false;
        }

        /// <summary>
        /// Of the options of a peer connection, the codecs' packetizers and depacketizers of their own: the answer takes the
        /// format of a codec of a depacketizer.
        /// </summary>
        public static void Apply(PeerConnectionOptions options)
        {
            foreach (var codec in _codecs)
            {
                if (codec.Value.Packetizer != null)
                    options.Packetizers[codec.Key] = codec.Value.Packetizer;
                if (codec.Value.Depacketizer != null)
                    options.Depacketizers[codec.Key] = codec.Value.Depacketizer;
            }
        }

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
}
