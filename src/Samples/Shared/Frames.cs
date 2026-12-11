using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Samples
{
    /// <summary>Shows frames as they are pushed into it, to turn one video into another.</summary>
    public sealed class FrameRelay : FrameProducer
    {
        public void Push(byte[] bgra, int width, int height) => Show(bgra, width * 4, width, height);
    }

    /// <summary>Captures a WPF element's picture as it is drawn, at the given frames per second: a canvas's stream.</summary>
    public sealed class CanvasCapture : FrameProducer
    {
        private readonly DispatcherTimer _timer;

        public CanvasCapture(FrameworkElement element, int fps = 30)
        {
            RenderTargetBitmap bitmap = null;
            byte[] bgra = null;
            var timer = _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0 / fps) };
            timer.Tick += (s, e) =>
            {
                // a multiple of 16 pixels each way, the size an encoder works in
                int width = (int)element.ActualWidth & ~15, height = (int)element.ActualHeight & ~15;
                if (width == 0 || height == 0)
                    return;
                if (bitmap?.PixelWidth != width || bitmap.PixelHeight != height)
                    (bitmap, bgra) = (new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32), new byte[width * height * 4]);
                bitmap.Clear();
                bitmap.Render(element);
                bitmap.CopyPixels(bgra, width * 4, 0);
                Show(bgra, width * 4, width, height);
            };
            timer.Start();
        }

        public void Stop() => _timer.Stop();
    }

    public static class Frames
    {
        /// <summary>Scales a frame's picture to another size using the nearest pixels.</summary>
        public static byte[] Resize(byte[] bgra, int width, int height, int newWidth, int newHeight)
        {
            var scaled = new byte[newWidth * newHeight * 4];
            for (int y = 0; y < newHeight; y++)
                for (int x = 0; x < newWidth; x++)
                    Buffer.BlockCopy(bgra, ((y * height / newHeight) * width + x * width / newWidth) * 4, scaled, (y * newWidth + x) * 4, 4);
            return scaled;
        }

        /// <summary>The part of a frame's picture inside the given rectangle.</summary>
        public static byte[] Crop(byte[] bgra, int width, int x, int y, int cropWidth, int cropHeight)
        {
            var cropped = new byte[cropWidth * cropHeight * 4];
            for (int row = 0; row < cropHeight; row++)
                Buffer.BlockCopy(bgra, ((y + row) * width + x) * 4, cropped, row * cropWidth * 4, cropWidth * 4);
            return cropped;
        }
    }
}
