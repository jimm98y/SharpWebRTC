using System.Windows;

namespace Samples
{
    // an audio call upgraded to video both ways: tracks added and negotiated again
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;
        private Microphone _microphone;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            var audio = new AudioSender(_pc1, _pc1.AddTrack("audio", MediaDirection.SendRecv, Formats.Pcmu));
            new AudioReceiver(_pc2, speaker: new Speaker());
            await Peers.Negotiate(_pc1, _pc2);
            Peers.Renegotiate(_pc1, _pc2);
            _microphone = new Microphone();
            _microphone.Frame += audio.Send;
            Status.Text = "audio";
        }

        private void Upgrade(object sender, RoutedEventArgs e)
        {
            var camera = VideoCapture.Camera();
            camera.Frame += new VideoSender(_pc1, _pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264)).Send;
            camera.Frame += new VideoSender(_pc2, _pc2.AddTrack("video", MediaDirection.SendOnly, Formats.H264)).Send;
            (Remote1.DataContext, Remote2.DataContext) = (new VideoReceiver(_pc1), new VideoReceiver(_pc2));
            Status.Text = "audio and video";
        }
    }
}
