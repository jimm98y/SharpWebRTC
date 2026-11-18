using System.Windows;

namespace Samples
{
    // a camera's raw frames processed - of the filter chosen - before they are shown, encoded and sent
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();

        public MainWindow()
        {
            InitializeComponent();
            Local.DataContext = _camera;
            int filter = 1;
            Filter.SelectionChanged += (s, e) => filter = Filter.SelectedIndex;
            _camera.Process = (bgra, width, height) => Filters.Apply(bgra, filter);
        }

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            _camera.Frame += video.Send;
        }
    }
}
