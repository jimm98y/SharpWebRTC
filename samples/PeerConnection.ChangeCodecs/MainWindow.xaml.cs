using System.Windows;

namespace Samples
{
    // a camera's video sent in the codec chosen before the call
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var track = pc1.AddTrack("video", MediaDirection.SendOnly, new[] { Formats.H264, Formats.H265, Formats.AV1, Formats.VP9 }[Codec.SelectedIndex]);
            var video = new VideoSender(pc1, track);
            video.Encoder.Failed += error => Peers.Ui(() => Negotiated.Text += $" - no encoder of {track.Formats[0].Name} here");
            Remote.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            Negotiated.Text = "negotiated: " + string.Join(", ", track.Formats.Select(f => $"{f.Name}/{f.ClockRate} ({f.PayloadType})"));
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
