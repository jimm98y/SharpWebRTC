using SharpMediaFoundationInterop.WPF;
using System.Windows;

namespace Samples
{
    /// <summary>Produces frames whose size may change; <see cref="Source"/>, which a view binds to, is replaced for each new size.</summary>
    public abstract class FrameProducer : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public PushVideoSource Source { get; private set; }

        /// <summary>Raised for each frame shown, BGRA top-down, with its width and height, on the thread that produced it.</summary>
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
                // repack the picture so each row is exactly its width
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
