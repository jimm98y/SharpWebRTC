using SharpSCTP.DataChannels;
using System.Windows;

namespace Samples
{
    // a data channel that both sides set up themselves, with the same id, before the call, instead of announcing it with DCEP
    public partial class MainWindow : Window
    {
        private DataChannel _channel1, _channel2;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            _channel1 = pc1.CreateDataChannel("chat", new DataChannelOptions { Negotiated = true, Id = 0 });
            _channel2 = pc2.CreateDataChannel("chat", new DataChannelOptions { Negotiated = true, Id = 0 });
            _channel1.Opened += (s, a) => Write("channel 1 open");
            _channel2.Opened += (s, a) => Write("channel 2 open");
            _channel2.MessageReceived += (s, a) => Write("received: " + a.Text);
            await Peers.Negotiate(pc1, pc2);
        }

        private void Send(object sender, RoutedEventArgs e) => _channel1.Send("Hello at " + DateTime.Now.ToLongTimeString());

        private void Write(string line) => Peers.Ui(() => Log.AppendText(line + "\n"));
    }
}
