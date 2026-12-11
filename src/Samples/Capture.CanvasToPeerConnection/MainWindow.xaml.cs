using System.Windows;

namespace Samples
{
    // what is drawn on a canvas, encoded and sent to a peer connection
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
            new CanvasCapture(Canvas).Frame += video.Send;
        }
    }
}
