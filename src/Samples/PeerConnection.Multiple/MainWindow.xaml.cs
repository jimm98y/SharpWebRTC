using System.Windows;

namespace Samples
{
    // a camera's video sent on two calls at once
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
            Remote1.DataContext = await Call();
            Remote2.DataContext = await Call();
        }

        private async Task<VideoReceiver> Call()
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var received = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            _camera.Frame += video.Send;
            return received;
        }
    }
}
