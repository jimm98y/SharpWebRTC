using SharpH26X;
using SharpWebRTC;

namespace Samples
{
    /// <summary>Reads the picture size from the SPS of an H.264 or H.265 access unit; the frames themselves are sent with PeerConnection.SendFrame and received through FrameReceived.</summary>
    public static class H26x
    {
        // finds the next start code at or after from: 00 00 01 or 00 00 00 01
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

        /// <summary>Reads the picture's size from an access unit with an SPS; returns false for one without.</summary>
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
}
