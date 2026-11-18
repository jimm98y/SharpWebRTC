using System.Windows;

namespace Samples
{
    // a call's ICE restarted: new credentials offered, the candidate pairs checked again, the media going on over the pair chosen anew
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(_pc1, _pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(_pc2);
            await Peers.Negotiate(_pc1, _pc2);
            _pc1.IceAgent.StateChanged += (s, state) => Write($"ICE {state}");
            _pc1.IceAgent.SelectedPairChanged += (s, pair) => Write($"pair chosen: {pair}");
            Write($"connected, of the credentials {_pc1.IceAgent.LocalUfrag}");
            VideoCapture.Camera().Frame += video.Send;
        }

        private async void Restart(object sender, RoutedEventArgs e)
        {
            // new credentials, of the next offer: of them, the answerer restarts too
            _pc1.IceAgent.Restart();
            await Peers.Negotiate(_pc1, _pc2);
            Write($"restarted, of the credentials {_pc1.IceAgent.LocalUfrag}");
        }

        private void Write(string line) => Peers.Ui(() => Log.AppendText($"{DateTime.Now:HH:mm:ss.fff} {line}\n"));
    }
}
