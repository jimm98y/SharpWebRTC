using System.Windows;

namespace Samples
{
    // a camera's video sent both ways between two instances of this app, signaled over TCP on the loopback
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Start(object sender, RoutedEventArgs e)
        {
            var camera = VideoCapture.Camera();
            Local.DataContext = camera;
            Status.Text = "Waiting for the other app...";
            var signaling = await Signaling.ConnectAsync();
            var pc = Peers.Create();
            var video = new VideoSender(pc, pc.AddTrack("video", MediaDirection.SendRecv, Formats.H264));
            signaling.Attach(pc);
            Remote.DataContext = new VideoReceiver(pc);
            camera.Frame += video.Send;
            pc.StateChanged += (s, state) => Peers.Ui(() => Status.Text = state.ToString());
        }
    }
}
