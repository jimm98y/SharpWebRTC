using System.Windows;

namespace Samples
{
    // a camera's video sent from peer 1 to peer 2, and what peer 2 receives forwarded - as it is, not encoded again - from peer 3 to peer 4
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();

        public MainWindow()
        {
            InitializeComponent();
            Local.DataContext = _camera;
        }

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2, pc3, pc4) = (Peers.Create(), Peers.Create(), Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var relay = pc3.AddTrack("video", MediaDirection.SendOnly, Formats.H264);
            var received = new VideoReceiver(pc2);
            var packetizer = new H26xPacketizer(pc3, relay, h265: false);
            received.Received += (au, length, timestamp) => packetizer.Send(au.AsSpan(0, length), timestamp, relay.Formats[0].PayloadType);
            pc4.KeyFrameRequested += (s, track) => video.Encoder.RequestKeyFrame();
            Relayed.DataContext = new VideoReceiver(pc4);
            await Peers.Negotiate(pc1, pc2);
            await Peers.Negotiate(pc3, pc4);
            _camera.Frame += video.Send;
        }
    }
}
