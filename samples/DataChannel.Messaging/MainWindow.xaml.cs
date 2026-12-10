using SharpSCTP.DataChannels;
using System.Windows;
using System.Windows.Controls;

namespace Samples
{
    // two people chatting, each on their own peer connection, over one data channel used in both directions
    public partial class MainWindow : Window
    {
        private DataChannel _alice, _bob;

        public MainWindow()
        {
            InitializeComponent();
            Start();
        }

        private async void Start()
        {
            var (alice, bob) = (Peers.Create(), Peers.Create());
            _alice = alice.CreateDataChannel("chat");
            _alice.MessageReceived += (s, m) => Receive(m, AliceLog, "Bob");
            bob.DataChannelReceived += (s, a) =>
            {
                _bob = a.Channel;
                _bob.MessageReceived += (c, m) => Receive(m, BobLog, "Alice");
            };
            await Peers.Negotiate(alice, bob);
        }

        private void SendAlice(object sender, RoutedEventArgs e) => Send(_alice, AliceMessage, AliceLog);

        private void SendBob(object sender, RoutedEventArgs e) => Send(_bob, BobMessage, BobLog);

        private static void Receive(DataChannelMessageEventArgs message, TextBox log, string from)
        {
            // the message is only valid while the event is being raised
            string text = message.Text;
            Peers.Ui(() => log.AppendText($"{from}: {text}\n"));
        }

        private static void Send(DataChannel channel, TextBox message, TextBox log)
        {
            channel.Send(message.Text);
            log.AppendText("me: " + message.Text + "\n");
            message.Clear();
        }
    }
}
