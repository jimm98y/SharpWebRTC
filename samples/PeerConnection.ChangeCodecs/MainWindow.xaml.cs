using System.Windows;

namespace Samples
{
    // a camera's video sent of the codec chosen before the call
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var track = pc1.AddTrack("video", MediaDirection.SendOnly, Codec.SelectedIndex == 0 ? Formats.H264 : Formats.H265);
            var video = new VideoSender(pc1, track);
            Remote.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            Negotiated.Text = "negotiated: " + string.Join(", ", track.Formats.Select(f => $"{f.Name}/{f.ClockRate} ({f.PayloadType})"));
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
