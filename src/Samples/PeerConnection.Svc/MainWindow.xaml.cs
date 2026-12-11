using System.Windows;

namespace Samples
{
    // a camera's video sent with the chosen temporal layers (scalable video coding), and the higher layers dropped as they are received, leaving fewer frames that all still decode
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            video.Encoder.TemporalLayers = (uint)Mode.SelectedIndex + 1;
            var received = new VideoReceiver(pc2);
            Remote.DataContext = received;
            var layers = new long[3];
            int upTo = UpTo.SelectedIndex;
            UpTo.SelectionChanged += (s, a) => upTo = UpTo.SelectedIndex;
            // each frame's layer comes from its prefix NAL unit; a frame without one is in the base layer
            received.Filter = (au, length) =>
            {
                int layer = 0;
                for (int i = 0; i + 6 < length; i++)
                    if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] & 0x1F) == 14)
                    {
                        layer = au[i + 6] >> 5;
                        break;
                    }
                layers[Math.Min(layer, 2)]++;
                return layer <= upTo;
            };
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            long decoded = 0;
            timer.Tick += (s, a) =>
            {
                Stats.Text = $"frames received of T0 {layers[0]}, T1 {layers[1]}, T2 {layers[2]}; decoded {received.FramesDecoded - decoded} a second";
                decoded = received.FramesDecoded;
            };
            timer.Start();
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
