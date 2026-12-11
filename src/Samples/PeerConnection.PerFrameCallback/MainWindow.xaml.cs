using System.Windows;

namespace Samples
{
    // a callback for each frame received and decoded: its number, size, RTP timestamp and the time since the previous one
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var received = new VideoReceiver(pc2);
            Remote.DataContext = received;
            uint timestamp = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            double last = 0;
            received.Received += (au, length, rtp) => timestamp = rtp;
            received.Frame += (bgra, width, height) =>
            {
                double now = clock.Elapsed.TotalMilliseconds, since = now - last;
                last = now;
                long frames = received.FramesDecoded;
                Peers.Ui(() => Metadata.Text = $"frame {frames}: {width}x{height}, RTP timestamp {timestamp}, {since:F1} ms after the one before");
            };
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
