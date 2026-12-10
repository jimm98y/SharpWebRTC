using SharpSCTP.DataChannels;
using System.Windows;

namespace Samples
{
    // data of the chosen size sent on a data channel, ordered or unordered, and how fast it went
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Send(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var channel = pc1.CreateDataChannel("data", new DataChannelOptions { Ordered = Ordered.IsChecked == true });
            long size = long.Parse(Megabytes.Text) << 20, received = 0;
            (Sent.Maximum, Received.Maximum) = (size, size);
            var clock = new System.Diagnostics.Stopwatch();
            pc2.DataChannelReceived += (s, a) => a.Channel.MessageReceived += (c, m) =>
            {
                long total = received += m.Data.Length;
                Peers.Ui(() =>
                {
                    Received.Value = total;
                    if (total == size)
                        Status.Text = $"{size >> 20} MB in {clock.Elapsed.TotalSeconds:F2} s: {size * 8 / clock.Elapsed.TotalSeconds / 1e6:F1} Mbps";
                });
            };
            var opened = new TaskCompletionSource();
            channel.Opened += (s, a) => opened.TrySetResult();
            await Peers.Negotiate(pc1, pc2);
            await opened.Task;
            clock.Start();
            var chunk = new byte[65536];
            for (long sent = 0; sent < size; sent += chunk.Length)
            {
                while (channel.BufferedAmount > 4 << 20)
                    await Task.Delay(1);
                channel.Send(chunk);
                Sent.Value = sent + chunk.Length;
            }
        }
    }
}
