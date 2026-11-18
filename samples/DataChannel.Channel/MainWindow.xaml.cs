using SharpSCTP.DataChannels;
using System.Windows;

namespace Samples
{
    // text both ways on a data channel between two instances of this app, signaled over TCP of the loopback
    public partial class MainWindow : Window
    {
        private DataChannel _channel;

        public MainWindow() => InitializeComponent();

        private async void Start(object sender, RoutedEventArgs e)
        {
            Status.Text = "Waiting for the other app...";
            var signaling = await Signaling.ConnectAsync();
            var pc = Peers.Create();
            // of the second the channel, announced to the first
            if (signaling.IsFirst)
                pc.DataChannelReceived += (s, a) => Use(a.Channel);
            else
                Use(pc.CreateDataChannel("chat"));
            signaling.Attach(pc);
        }

        private void Use(DataChannel channel)
        {
            _channel = channel;
            channel.Opened += (s, a) => Peers.Ui(() => Status.Text = "Connected");
            channel.MessageReceived += (s, m) =>
            {
                // valid while it is raised
                string text = m.Text;
                Peers.Ui(() => Log.AppendText("them: " + text + "\n"));
            };
        }

        private void Send(object sender, RoutedEventArgs e)
        {
            _channel?.Send(Message.Text);
            Log.AppendText("me: " + Message.Text + "\n");
            Message.Clear();
        }
    }
}
