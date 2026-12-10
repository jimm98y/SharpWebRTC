using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Samples
{
    // a camera's video sent at the chosen bitrate, which can be changed during the call, and the bitrate graphed
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private long _bytes;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
            Bandwidth.SelectionChanged += (s, a) => video.Encoder.Bitrate = uint.Parse((string)((ComboBoxItem)Bandwidth.SelectedItem).Tag);
            video.Encoder.Bitrate = 4_000_000;
            _timer.Tick += (s, a) =>
            {
                long bytes = pc1.GetStats().Outbound.Sum(o => o.BytesSent), rate = (bytes - _bytes) * 8;
                _bytes = bytes;
                Rate.Text = $"{rate / 1000} kbps";
                // the last minute, with 4 Mbps at the top
                foreach (int i in Enumerable.Range(0, Graph.Points.Count))
                    Graph.Points[i] = new Point(Graph.Points[i].X - 10, Graph.Points[i].Y);
                Graph.Points.Add(new Point(600, 146 - Math.Min(146, rate * 146 / 4_000_000)));
                if (Graph.Points.Count > 60)
                    Graph.Points.RemoveAt(0);
            };
            _timer.Start();
        }
    }
}
