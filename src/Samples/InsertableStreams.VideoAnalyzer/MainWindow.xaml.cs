using System.Windows;

namespace Samples
{
    // each encoded frame received is inspected: its codec, size, whether it is a key frame, and the bitrate
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var received = new VideoReceiver(pc2);
            Remote.DataContext = received;
            long frames = 0, keyFrames = 0, bytes = 0, lastKeyFrameSize = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            received.Received += (au, length, timestamp) =>
            {
                frames++;
                bytes += length;
                // a key frame contains an IDR slice, which in H.264 is NAL unit type 5
                bool key = false;
                for (int i = 0; i + 3 < length && !key; i++)
                    key = au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] & 0x1F) == 5;
                if (key)
                    (keyFrames, lastKeyFrameSize) = (keyFrames + 1, length);
                string text = $"codec: H264\nsize: {received.Source?.Width}x{received.Source?.Height}\nframes: {frames}\nkey frames: {keyFrames}\n" +
                    $"last frame: {length} bytes{(key ? ", key" : "")}\nlast key frame: {lastKeyFrameSize} bytes\nbitrate: {bytes * 8 / Math.Max(1, clock.ElapsedMilliseconds)} kbps";
                Peers.Ui(() => Analysis.Text = text);
            };
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
