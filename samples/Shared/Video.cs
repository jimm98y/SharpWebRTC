using SharpMediaFoundationInterop;
using SharpMediaFoundationInterop.Codecs;
using SharpWebRTC;
using SharpWebRTC.SDP;
using SharpMediaFoundationInterop.Input;
using System.Diagnostics;

namespace Samples
{
    /// <summary>Frames from a camera or a screen, BGRA top-down, captured on a dedicated thread until disposed.</summary>
    public sealed class VideoCapture : FrameProducer, IDisposable
    {
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        private VideoCapture(Func<IMediaVideoSource> open, int fps) => new Thread(() => Run(open, fps)) { IsBackground = true }.Start();

        /// <summary>Opens a camera at its largest size that is no larger than the one given; 0 means its largest size.</summary>
        public static VideoCapture Camera(MediaDevice camera = null, int fps = 30, uint maxWidth = 0, uint maxHeight = 0) =>
            new VideoCapture(() => MediaDevices.CreateCameraCapture(camera, maxWidth, maxHeight), fps);

        public static VideoCapture Screen(MediaDevice screen = null, int fps = 15) => new VideoCapture(() => MediaDevices.CreateScreenCapture(screen, topDown: true), fps);

        /// <summary>The camera's pan, tilt, zoom, exposure and so on, once it is open; null for a screen.</summary>
        public ICameraControl Controls { get; private set; }

        /// <summary>Raised once the device is open.</summary>
        public event Action Opened;

        /// <summary>Called with each frame before it is shown, to change it in place: BGRA top-down, with its width and height.</summary>
        public Action<byte[], int, int> Process { get; set; }

        private void Run(Func<IMediaVideoSource> open, int fps)
        {
            using var device = open();
            try
            {
                device.Initialize();
            }
            catch (Exception)
            {
                // no camera: play the bunny video instead
                var player = new VideoReceiver();
                player.Frame += (bgra, width, height) =>
                {
                    Process?.Invoke(bgra, width, height);
                    Show(bgra, width * 4, width, height);
                };
                var video = new Mp4Video();
                video.AccessUnit += (au, length, timestamp) => player.Decode(au, length, "H264", timestamp);
                _stop.Token.Register(video.Dispose);
                return;
            }
            Controls = device as ICameraControl;
            Peers.Ui(() => Opened?.Invoke());
            int width = (int)device.Width, height = (int)device.Height;
            var input = new byte[device.OutputSize];
            bool rgb = device.OutputFormat == MediaFormats.RGB32;
            using var converter = rgb ? null : MediaCodecs.CreateColorConverter(device.OutputFormat, MediaFormats.RGB32, new ColorConverterOptions { Width = (uint)width, Height = (uint)height, TopDown = true });
            converter?.Initialize();
            var bgra = new byte[width * height * 4];
            var clock = Stopwatch.StartNew();
            for (long frame = 0; !_stop.IsCancellationRequested;)
            {
                if (!device.ReadSample(input, out long timestamp))
                {
                    Thread.Sleep(5);
                    continue;
                }
                if (clock.ElapsedMilliseconds * fps < frame * 1000)
                    continue;
                frame = clock.ElapsedMilliseconds * fps / 1000 + 1;
                if (rgb)
                    bgra = input;
                else if (!converter.ProcessInput(input, timestamp) || !converter.ProcessOutput(ref bgra, out _))
                    continue;
                Process?.Invoke(bgra, width, height);
                Show(bgra, width * 4, width, height);
            }
        }

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>
    /// Encodes BGRA top-down frames as H.264, H.265, AV1 or VP9. The encoder is created again when the size or bitrate
    /// changes, or when a key frame is requested.
    /// </summary>
    public sealed class VideoEncoder : IDisposable
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private IMediaVideoEncoder _encoder;
        private IMediaVideoTransform _converter;
        private byte[] _nv12, _au, _cropped;
        private int _width, _height;
        private VideoCodec _codec;
        private VideoCodec? _failed;
        private volatile bool _restart;
        private uint _bitrate = 1_500_000;

        public VideoCodec Codec { get; set; } = VideoCodec.H264;

        public uint Bitrate { get => _bitrate; set { _bitrate = value; _restart = true; } }

        public uint Fps { get; set; } = 30;

        /// <summary>The number of temporal layers for scalable video coding; 0 or 1 means none.</summary>
        public uint TemporalLayers { get; set; }

        /// <summary>Called with each encoded access unit (Annex B for H.264 or H.265) and its length before <see cref="Encoded"/>, to change it in place.</summary>
        public Action<byte[], int> Transform { get; set; }

        /// <summary>Raised for each encoded access unit (Annex B for H.264 or H.265, a temporal unit for AV1, a frame for VP9) with its length and its 90 kHz timestamp.</summary>
        public event Action<byte[], int, uint> Encoded;

        /// <summary>Raised once with the error when there is no encoder for the codec on this machine (AV1 or VP9 without a GPU or extension that supports them); no frames are sent in that codec.</summary>
        public event Action<Exception> Failed;

        /// <summary>Makes the next frame a key frame.</summary>
        public void RequestKeyFrame() => _restart = true;

        public void Encode(byte[] bgra, int width, int height)
        {
            if (Codec == _failed)
                return;
            if (_encoder == null || _restart || width != _width || height != _height || Codec != _codec)
            {
                try
                {
                    Create(width, height);
                }
                catch (NotSupportedException e)
                {
                    Dispose();
                    _failed = Codec;
                    Failed?.Invoke(e);
                    return;
                }
            }
            long ticks = _clock.Elapsed.Ticks;
            int encoded = (int)_encoder.Width * (int)_encoder.Height * 4;
            if (_cropped != null)
            {
                // keep the picture's top left at the size the encoder works in, a multiple of 16 pixels each way: with padding
                // instead, an encoder that does not crop would show the rest as black
                for (int y = 0; y < _encoder.Height; y++)
                    Buffer.BlockCopy(bgra, y * width * 4, _cropped, y * (int)_encoder.Width * 4, (int)_encoder.Width * 4);
                bgra = _cropped;
            }
            if (!_converter.ProcessInput(bgra.AsSpan(0, encoded), ticks) || !_converter.ProcessOutput(ref _nv12, out _) || !_encoder.ProcessInput(_nv12, ticks))
                return;
            uint timestamp = (uint)(ticks * 9 / 1000);
            while (_encoder.ProcessOutput(ref _au, out uint length))
            {
                Transform?.Invoke(_au, (int)length);
                Encoded?.Invoke(_au, (int)length, timestamp);
            }
        }

        private void Create(int width, int height)
        {
            Dispose();
            _restart = false;
            (_width, _height, _codec) = (width, height, Codec);
            _encoder = MediaCodecs.CreateVideoEncoder(_codec, new VideoEncoderOptions { Width = (uint)width & ~15u, Height = (uint)height & ~15u, FpsNom = Fps, FpsDenom = 1, Bitrate = _bitrate, RateControl = RateControlMode.ConstantBitrate, KeyFrameInterval = Fps * 2, LowLatency = true, TemporalLayers = TemporalLayers });
            _encoder.Initialize();
            _converter = MediaCodecs.CreateColorConverter(MediaFormats.RGB32, MediaFormats.NV12, new ColorConverterOptions { Width = _encoder.Width, Height = _encoder.Height, TopDown = true });
            _converter.Initialize();
            _cropped = _encoder.Width != width ? new byte[_encoder.Width * _encoder.Height * 4] : null;
            _nv12 = new byte[_converter.OutputSize];
            _au = new byte[_encoder.OutputSize];
        }

        public void Dispose()
        {
            _encoder?.Dispose();
            _converter?.Dispose();
            _encoder = null;
        }
    }

    /// <summary>Encodes BGRA top-down frames in the track's codec (H.264, H.265, AV1 or VP9) and sends them on the track.</summary>
    public sealed class VideoSender
    {
        private readonly MediaTrack _track;

        public VideoSender(PeerConnection pc, MediaTrack track)
        {
            _track = track;
            pc.KeyFrameRequested += (s, t) => { if (t == track) Encoder.RequestKeyFrame(); };
            Encoder.Encoded += (au, length, timestamp) =>
            {
                var format = track.Formats.First(f => VideoCodecs.IsSupported(f.Name));
                pc.SendFrame(track, au.AsSpan(0, length), timestamp, format.PayloadType);
            };
        }

        public VideoEncoder Encoder { get; } = new VideoEncoder();

        public void Send(byte[] bgra, int width, int height)
        {
            var format = _track.Formats.FirstOrDefault(f => VideoCodecs.IsSupported(f.Name));
            if (format == null || !_track.IsSending)
                return;
            Encoder.Codec = VideoCodecs.Of(format.Name);
            Encoder.Encode(bgra, width, height);
        }
    }

    /// <summary>Decodes the H.264, H.265, AV1 or VP9 video received on a track and shows its frames through <see cref="FrameProducer.Source"/>.</summary>
    public sealed class VideoReceiver : FrameProducer, IDisposable
    {
        private readonly PeerConnection _pc;
        private readonly MediaTrack _track;
        private IMediaVideoTransform _decoder, _converter;
        private byte[] _nv12, _bgra;
        private string _codec;
        private uint _width, _height;

        /// <summary>Receives the given track, or every video track when it is null; without a peer connection, only what is passed to <see cref="Decode"/> is decoded.</summary>
        public VideoReceiver(PeerConnection pc = null, MediaTrack track = null)
        {
            _pc = pc;
            _track = track;
            if (pc != null)
                pc.FrameReceived += OnFrame;
        }

        /// <summary>Called with each received access unit (Annex B for H.264 or H.265) and its length before it is decoded, to change it in place.</summary>
        public Action<byte[], int> Transform { get; set; }

        /// <summary>Raised for each received access unit (Annex B for H.264 or H.265, a temporal unit for AV1, a frame for VP9) with its length and RTP timestamp.</summary>
        public event Action<byte[], int, uint> Received;

        /// <summary>Decides for each received access unit whether to decode it; returning false drops it.</summary>
        public Func<byte[], int, bool> Filter { get; set; }

        /// <summary>The number of frames decoded.</summary>
        public long FramesDecoded { get; private set; }

        private void OnFrame(object sender, EncodedFrameEventArgs e)
        {
            if (e.Track.Kind != "video" || (_track != null && e.Track != _track) || !VideoCodecs.IsSupported(e.Format.Name))
                return;
            // when a frame is lost, the connection asks for a key frame itself; when there is nothing to decode from yet (we joined in the middle), this asks
            if (!Decode(e.Buffer, e.Count, e.Format.Name, e.Timestamp))
                _pc.RequestKeyFrame(e.Track);
        }

        /// <summary>
        /// Decodes an access unit in the codec with the given encoding name (H264, H265, AV1, VP9). Returns false until an
        /// access unit that gives the picture's size has arrived: an SPS, a sequence header or a key frame.
        /// </summary>
        public bool Decode(byte[] au, int length, string codec, uint timestamp)
        {
            Transform?.Invoke(au, length);
            Received?.Invoke(au, length, timestamp);
            if (Filter != null && !Filter(au, length))
                return true;
            try
            {
                if (VideoCodecs.TryGetSize(codec, au.AsSpan(0, length), out uint width, out uint height) && (width != _width || height != _height || codec != _codec || _decoder == null))
                    Create(codec, width, height);
            }
            catch (Exception)
            {
                return true; // the size could not be read, for example because the frame is encrypted
            }
            if (_decoder == null)
                return false;
            if (!_decoder.ProcessInput(au.AsSpan(0, length), timestamp))
                return true;
            while (_decoder.ProcessOutput(ref _nv12, out _, out long time))
            {
                if (!_converter.ProcessInput(_nv12, time) || !_converter.ProcessOutput(ref _bgra, out _))
                    continue;
                FramesDecoded++;
                Show(_bgra, (int)_decoder.Width * 4, (int)_width, (int)_height);
            }
            return true;
        }

        private void Create(string codec, uint width, uint height)
        {
            Dispose();
            (_width, _height, _codec) = (width, height, codec);
            // the decoder uses the coded size, rounded up to 16 pixels each way; the picture is its top left part
            _decoder = MediaCodecs.CreateVideoDecoder(VideoCodecs.Of(codec), new VideoDecoderOptions { Width = (width + 15) & ~15u, Height = (height + 15) & ~15u, LowLatency = true });
            _decoder.Initialize();
            _converter = MediaCodecs.CreateColorConverter(MediaFormats.NV12, MediaFormats.RGB32, new ColorConverterOptions { Width = _decoder.Width, Height = _decoder.Height, TopDown = true });
            _converter.Initialize();
            _nv12 = new byte[_decoder.OutputSize];
            _bgra = new byte[_converter.OutputSize];
        }

        public void Dispose()
        {
            _decoder?.Dispose();
            _converter?.Dispose();
            _decoder = null;
        }
    }

    /// <summary>Filters that change a frame's BGRA pixels in place: 1 grayscale, 2 sepia, 3 inverted; any other value does nothing.</summary>
    public static class Filters
    {
        public static void Apply(byte[] bgra, int filter)
        {
            if (filter < 1 || filter > 3)
                return;
            for (int i = 0; i + 3 < bgra.Length; i += 4)
            {
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2], y = (r * 77 + g * 150 + b * 29) >> 8;
                (bgra[i], bgra[i + 1], bgra[i + 2]) = filter switch
                {
                    1 => ((byte)y, (byte)y, (byte)y),
                    2 => ((byte)Math.Min(255, y * 131 >> 8), (byte)Math.Min(255, y * 175 >> 8), (byte)Math.Min(255, y * 201 >> 8)),
                    _ => ((byte)(255 - b), (byte)(255 - g), (byte)(255 - r)),
                };
            }
        }
    }

    public static class Formats
    {
        public static RtpFormat H264 => new RtpFormat { PayloadType = 102, Name = "H264", ClockRate = 90000, Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f" };
        public static RtpFormat H265 => new RtpFormat { PayloadType = 104, Name = "H265", ClockRate = 90000 };
        public static RtpFormat AV1 => new RtpFormat { PayloadType = 45, Name = "AV1", ClockRate = 90000 };
        public static RtpFormat VP9 => new RtpFormat { PayloadType = 98, Name = "VP9", ClockRate = 90000, Parameters = "profile-id=0" };
        public static RtpFormat Pcmu => new RtpFormat { PayloadType = 0, Name = "PCMU", ClockRate = 8000, Channels = 1 };
        public static RtpFormat Pcma => new RtpFormat { PayloadType = 8, Name = "PCMA", ClockRate = 8000, Channels = 1 };
        public static RtpFormat TelephoneEvent => new RtpFormat { PayloadType = 101, Name = "telephone-event", ClockRate = 8000, Parameters = "0-16" };
    }
}

namespace Samples
{
    public static class CameraSliders
    {
        /// <summary>
        /// Binds a slider to a camera property once the camera is open: the slider takes the property's range and sets it as
        /// it moves, and stays disabled if the camera lacks the property. With a check box, the camera sets the property
        /// itself while the box is checked.
        /// </summary>
        public static void Bind(this VideoCapture camera, System.Windows.Controls.Slider slider, CameraProperty property, System.Windows.Controls.CheckBox auto = null)
        {
            slider.IsEnabled = false;
            camera.Opened += () =>
            {
                var controls = camera.Controls;
                if (controls == null || !controls.TryGetRange(property, out int min, out int max, out int step, out _) || min >= max)
                    return;
                controls.TryGet(property, out int value, out bool isAuto);
                (slider.Minimum, slider.Maximum, slider.SmallChange, slider.Value, slider.IsEnabled) = (min, max, Math.Max(1, step), value, true);
                slider.ValueChanged += (s, e) => controls.TrySet(property, (int)slider.Value);
                if (auto != null)
                {
                    auto.IsChecked = isAuto;
                    auto.Click += (s, e) => controls.TrySet(property, (int)slider.Value, auto.IsChecked == true);
                }
            };
        }
    }
}
