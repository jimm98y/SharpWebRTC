using SharpMediaFoundationInterop.Codecs;
using SharpRTP;
using SharpWebRTC;
using SharpWebRTC.SDP;

namespace Samples
{
    /// <summary>Reads the picture's size from an access unit that carries it (an SPS, a sequence header or a key frame); returns false for one that does not.</summary>
    public delegate bool FrameSizeReader(ReadOnlySpan<byte> au, out uint width, out uint height);

    /// <summary>
    /// A video codec used by the samples: its encoder and decoder, how to read the picture size from its access units, and,
    /// for a codec SharpWebRTC does not support or one that replaces SharpWebRTC's own, its packetizer and depacketizer.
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

        /// <summary>When null, SharpWebRTC's packetizer for the codec's name is used.</summary>
        public Func<RtpFormat, IRTPPacketizer> Packetizer { get; }

        /// <summary>When null, SharpWebRTC's depacketizer for the codec's name is used.</summary>
        public Func<RtpFormat, IRTPDepacketizer> Depacketizer { get; }
    }

    /// <summary>
    /// The video codecs the samples send and receive, keyed by their encoding names as they appear in the rtpmap, in any
    /// case. Initially these are H.264, H.265, AV1 and VP9. Call <see cref="Register"/> to add or replace a codec before
    /// the peer connections are created with <see cref="Peers.Create"/>, which then use its packetizer, depacketizer and format.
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

        /// <summary>The codecs, keyed by encoding name.</summary>
        public static IReadOnlyDictionary<string, VideoCodecInfo> Codecs => _codecs;

        /// <summary>Adds a codec, or replaces the one with the same name; the name is the encoding name in its rtpmap.</summary>
        public static void Register(string name, VideoCodecInfo codec) => _codecs[name ?? throw new ArgumentNullException(nameof(name))] = codec ?? throw new ArgumentNullException(nameof(codec));

        public static bool IsSupported(string name) => name != null && _codecs.ContainsKey(name);

        public static VideoCodec Of(string name) =>
            name != null && _codecs.TryGetValue(name, out var codec) ? codec.Codec : throw new ArgumentException($"Not a codec of the samples: {name}", nameof(name));

        /// <summary>
        /// Reads the picture's size from an access unit that carries it: for H.264 and H.265 one with an SPS, for AV1 one
        /// with a sequence header, for VP9 a key frame. Returns false for one that does not.
        /// </summary>
        public static bool TryGetSize(string name, ReadOnlySpan<byte> au, out uint width, out uint height)
        {
            if (name != null && _codecs.TryGetValue(name, out var codec))
                return codec.TryGetSize(au, out width, out height);
            width = height = 0;
            return false;
        }

        /// <summary>
        /// Adds the codecs' own packetizers and depacketizers to a peer connection's options; the answer then accepts the
        /// format of each codec that has a depacketizer.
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

        // the maximum frame size from a sequence header OBU (AV1 5.5)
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

        // the size from a key frame's uncompressed header (VP9 6.2); for a superframe, from its first frame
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
