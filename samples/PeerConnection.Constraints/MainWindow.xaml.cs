using System.Windows;
using System.Windows.Threading;

namespace Samples
{
    // a camera's video sent of the width and frame rate chosen - scaled, frames dropped - and the statistics of both sides
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        public MainWindow()
        {
            InitializeComponent();
            Local.DataContext = _camera;
        }

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var received = new VideoReceiver(pc2);
            Remote.DataContext = received;
            await Peers.Negotiate(pc1, pc2);
            int maxWidth = 640, fps = 30;
            long sent = 0;
            WidthSlider.ValueChanged += (s, a) => maxWidth = (int)WidthSlider.Value;
            FrameRate.ValueChanged += (s, a) => fps = (int)FrameRate.Value;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _camera.Frame += (bgra, width, height) =>
            {
                if (sent * 1000 > clock.ElapsedMilliseconds * fps)
                    return;
                sent++;
                int w = Math.Min(width, maxWidth) & ~15, h = height * w / width & ~15;
                video.Send(w == width ? bgra : Frames.Resize(bgra, width, height, w, h), w, h);
            };
            _timer.Tick += (s, a) =>
            {
                var o = pc1.GetStats().Outbound.First();
                var i = pc2.GetStats().Inbound.FirstOrDefault();
                Stats.Text = $"sent: {o.PacketsSent} packets, {o.BytesSent} bytes, round trip {o.RoundTripTime?.TotalMilliseconds:F1} ms\n" +
                    $"received: {received.Source?.Width}x{received.Source?.Height}, {received.FramesDecoded} frames, {i?.PacketsReceived} packets, {i?.PacketsLost} lost, jitter {i?.Jitter.TotalMilliseconds:F1} ms";
            };
            _timer.Start();
        }
    }
}
