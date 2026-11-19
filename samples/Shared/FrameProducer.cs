using SharpMediaFoundationInterop.WPF;
using System.Windows;

namespace Samples
{
    /// <summary>What makes frames of a size it may change: its <see cref="Source"/> a new one of each, for a view to bind to.</summary>
    public abstract class FrameProducer : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public PushVideoSource Source { get; private set; }

        /// <summary>Of each frame shown, BGRA top-down, of its width and height: on the thread it was made on.</summary>
        public event Action<byte[], int, int> Frame;

        protected void Show(byte[] bgra, int stride, int width, int height)
        {
            var source = Source;
            if (source == null || source.Width != width || source.Height != height)
            {
                Source = source = new PushVideoSource(width, height);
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
