using SharpMediaFoundationInterop.Utils;
using SharpMediaFoundationInterop.WPF;
using System.Windows;
using System.Windows.Media;
using PixelFormat = SharpMediaFoundationInterop.WPF.PixelFormat;
using System.Windows.Media.Imaging;

namespace Samples
{
    /// <summary>
    /// A video of the frames pushed into it - BGRA, top-down, all of one size - for a <see cref="MediaControl"/> to show,
    /// the latest each time it asks, as soon as it comes.
    /// </summary>
    public sealed class FrameSource : IVideoSource
    {
        private readonly TaskCompletionSource _first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _lock = new object();
        private byte[] _latest;
        private bool _fresh;

        public FrameSource(int width, int height)
        {
            Width = width;
            Height = height;
            _latest = new byte[width * height * 4];
            VideoInfo = new VideoInfo { Width = (uint)width, Height = (uint)height, OriginalWidth = (uint)width, OriginalHeight = (uint)height, PixelFormat = PixelFormat.BGRA32 };
        }

        public int Width { get; }
        public int Height { get; }
        public VideoInfo VideoInfo { get; }
        public bool IsStill => false;

        /// <summary>Of a frame of rows of <paramref name="stride"/> bytes, the picture of <see cref="Width"/> by <see cref="Height"/>.</summary>
        public void Push(ReadOnlySpan<byte> bgra, int stride)
        {
            lock (_lock)
            {
                for (int y = 0; y < Height; y++)
                    bgra.Slice(y * stride, Width * 4).CopyTo(_latest.AsSpan(y * Width * 4));
                _fresh = true;
            }
            _first.TrySetResult();
        }

        /// <summary>The latest frame, as a bitmap: a snapshot.</summary>
        public BitmapSource Snapshot()
        {
            lock (_lock)
                return BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, _latest, Width * 4);
        }

        /// <summary>A copy of the latest frame's pixels.</summary>
        public byte[] Copy()
        {
            lock (_lock)
                return (byte[])_latest.Clone();
        }

        public Task InitializeAsync() => _first.Task;

        public byte[] GetVideoSample(out long timestamp)
        {
            timestamp = -1;
            lock (_lock)
            {
                if (!_fresh)
                    return Array.Empty<byte>();
                _fresh = false;
                var frame = FramePool.Shared.Rent(_latest.Length);
                _latest.CopyTo(frame, 0);
                return frame;
            }
        }

        public void ReturnVideoSample(byte[] sample) => FramePool.Shared.Return(sample);
        public object GetVideoFrame(out long timestamp) => GetVideoSample(out timestamp);
        public void ReturnVideoFrame(object frame) => ReturnVideoSample((byte[])frame);
        public bool TrySetOutputFormat(PixelFormat format) => false;
        public bool TryUseDirect3D(Direct3DDevice device) => false;
        public void SetSuspended(bool suspended) { }
        public void Dispose() { }
    }

    /// <summary>What makes frames of a size it may change: its <see cref="Source"/> a new one of each, for a view to bind to.</summary>
    public abstract class FrameProducer : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public FrameSource Source { get; private set; }

        /// <summary>Of each frame shown, BGRA top-down, of its width and height: on the thread it was made on.</summary>
        public event Action<byte[], int, int> Frame;

        protected void Show(byte[] bgra, int stride, int width, int height)
        {
            var source = Source;
            if (source == null || source.Width != width || source.Height != height)
            {
                Source = source = new FrameSource(width, height);
                Application.Current?.Dispatcher.BeginInvoke(() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Source))));
            }
            if (stride != width * 4)
            {
                // the picture of rows of its own width
                if (_packed?.Length != width * height * 4)
                    _packed = new byte[width * height * 4];
                for (int y = 0; y < height; y++)
                    Buffer.BlockCopy(bgra, y * stride, _packed, y * width * 4, width * 4);
                bgra = _packed;
            }
            Frame?.Invoke(bgra, width, height);
            source.Push(bgra, width * 4);
        }

        private byte[] _packed;
    }
}
