using SharpWebRTC;
using System.Windows;

namespace Samples
{
    // a camera's video, from one peer connection to another in the same app
    public partial class MainWindow : Window
    {
        private VideoCapture _camera;
        private PeerConnection _pc1, _pc2;

        public MainWindow() => InitializeComponent();

        private void Start(object sender, RoutedEventArgs e) => Local.DataContext = _camera = VideoCapture.Camera();

        private async void Call(object sender, RoutedEventArgs e)
        {
            _pc1 = Peers.Create();
            _pc2 = Peers.Create();
            var video = new VideoSender(_pc1, _pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(_pc2);
            await Peers.Negotiate(_pc1, _pc2);
            _camera.Frame += video.Send;
        }

        private void HangUp(object sender, RoutedEventArgs e)
        {
            _pc1?.Dispose();
            _pc2?.Dispose();
            Remote.DataContext = null;
        }
    }
}
