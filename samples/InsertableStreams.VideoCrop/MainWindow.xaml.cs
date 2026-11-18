using System.Windows;

namespace Samples
{
    // a camera's raw frames cropped - to the middle half each way - before they are encoded and sent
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
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            _camera.Frame += (bgra, width, height) =>
            {
                int w = width / 2 & ~15, h = height / 2 & ~15;
                video.Send(Frames.Crop(bgra, width, width / 4, height / 4, w, h), w, h);
            };
        }
    }
}
