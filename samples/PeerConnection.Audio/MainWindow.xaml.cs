using System.Windows;
using System.Windows.Threading;

namespace Samples
{
    // a microphone's sound sent in the chosen codec from one peer connection to another, and played
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;
        private Microphone _microphone;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        public MainWindow()
        {
            InitializeComponent();
            _timer.Tick += (s, e) =>
            {
                var o = _pc1?.GetStats().Outbound.FirstOrDefault();
                var i = _pc2?.GetStats().Inbound.FirstOrDefault();
                Stats.Text = $"sent {o?.PacketsSent} packets, {o?.BytesSent} bytes; received {i?.PacketsReceived} packets, {i?.PacketsLost} lost";
            };
        }

        private async void Call(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            var audio = new AudioSender(_pc1, _pc1.AddTrack("audio", MediaDirection.SendOnly, Codec.SelectedIndex == 0 ? Formats.Pcmu : Formats.Pcma));
            var received = new AudioReceiver(_pc2, speaker: new Speaker());
            received.Frame += pcm => Peers.Ui(() => Level.Value = received.Level);
            await Peers.Negotiate(_pc1, _pc2);
            _microphone = new Microphone();
            _microphone.Frame += audio.Send;
            _timer.Start();
        }

        private void HangUp(object sender, RoutedEventArgs e)
        {
            _microphone?.Dispose();
            _pc1?.Dispose();
            _pc2?.Dispose();
        }
    }
}
