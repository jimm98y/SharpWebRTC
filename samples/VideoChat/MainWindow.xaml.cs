using System.Windows;

namespace Samples
{
    // a video call with camera and microphone, both ways between two instances of this app, signaled over TCP on the loopback
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Join(object sender, RoutedEventArgs e)
        {
            var camera = VideoCapture.Camera();
            Local.DataContext = camera;
            Status.Text = "Waiting for the other app...";
            var signaling = await Signaling.ConnectAsync();
            var pc = Peers.Create();
            var video = new VideoSender(pc, pc.AddTrack("video", MediaDirection.SendRecv, Formats.H264));
            var audio = new AudioSender(pc, pc.AddTrack("audio", MediaDirection.SendRecv, Formats.Pcmu));
            Remote.DataContext = new VideoReceiver(pc);
            new AudioReceiver(pc, speaker: new Speaker());
            camera.Frame += video.Send;
            new Microphone().Frame += audio.Send;
            pc.StateChanged += (s, state) => Peers.Ui(() => Status.Text = state.ToString());
            signaling.Attach(pc);
        }
    }
}
