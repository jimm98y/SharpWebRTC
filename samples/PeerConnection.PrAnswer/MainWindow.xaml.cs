using System.Windows;

namespace Samples
{
    // an offer answered provisionally, with early media flowing, and then finally when the call is accepted
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1;
        private string _answer;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            _pc1 = Peers.Create();
            var pc2 = Peers.Create();
            var video = new VideoSender(_pc1, _pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            Remote.DataContext = new VideoReceiver(pc2);
            _answer = await pc2.CreateAnswerAsync(await _pc1.CreateOfferAsync());
            _pc1.SetAnswer(_answer, provisional: true);
            State.Text = $"{_pc1.SignalingState}: ringing, of early media";
            VideoCapture.Camera().Frame += video.Send;
        }

        private void Accept(object sender, RoutedEventArgs e)
        {
            _pc1.SetAnswer(_answer);
            State.Text = $"{_pc1.SignalingState}: accepted";
        }
    }
}
