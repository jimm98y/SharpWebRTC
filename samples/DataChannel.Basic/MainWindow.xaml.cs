using SharpSCTP.DataChannels;
using System.Windows;

namespace Samples
{
    // text sent on a data channel from one peer connection to another
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;
        private DataChannel _channel;

        public MainWindow() => InitializeComponent();

        private async void Start(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            _channel = _pc1.CreateDataChannel("text");
            _pc2.DataChannelReceived += (s, a) => a.Channel.MessageReceived += (c, m) =>
            {
                // the message is only valid while the event is being raised
                string text = m.Text;
                Peers.Ui(() => Incoming.Text = text);
            };
            await Peers.Negotiate(_pc1, _pc2);
        }

        private void Send(object sender, RoutedEventArgs e) => _channel.Send(Outgoing.Text);

        private void Stop(object sender, RoutedEventArgs e)
        {
            _pc1.Dispose();
            _pc2.Dispose();
        }
    }
}
