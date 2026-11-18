using System.Windows;

namespace Samples
{
    // a video received drawn of the app's own: on the faces of a turning cube
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Start();
        }

        private async void Start()
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Video.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
        }
    }
}
