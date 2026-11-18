using System.Windows;

namespace Samples
{
    // a file sent on a data channel in chunks, kept from filling the channel's buffer, and saved as it is received
    public partial class MainWindow : Window
    {
        private const int Chunk = 16384;

        public MainWindow() => InitializeComponent();

        private async void SendFile(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog();
            if (dialog.ShowDialog() != true)
                return;
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var channel = pc1.CreateDataChannel("file");
            string target = Path.Combine(AppContext.BaseDirectory, "received-" + Path.GetFileName(dialog.FileName));
            long size = new FileInfo(dialog.FileName).Length;
            (Sent.Maximum, Received.Maximum) = (size, size);
            pc2.DataChannelReceived += (s, a) =>
            {
                var file = File.Create(target);
                a.Channel.MessageReceived += (c, m) =>
                {
                    file.Write(m.Data.Span);
                    long received = file.Length;
                    if (received == size)
                        file.Dispose();
                    Peers.Ui(() =>
                    {
                        Received.Value = received;
                        if (received == size)
                            Status.Text = "Saved as " + target;
                    });
                };
            };
            var opened = new TaskCompletionSource();
            channel.Opened += (s, a) => opened.TrySetResult();
            await Peers.Negotiate(pc1, pc2);
            await opened.Task;
            using var source = File.OpenRead(dialog.FileName);
            var buffer = new byte[Chunk];
            for (int read; (read = source.Read(buffer)) > 0;)
            {
                // no more than a megabyte waiting to be sent
                while (channel.BufferedAmount > 1 << 20)
                    await Task.Delay(5);
                channel.Send(buffer, 0, read);
                Sent.Value = source.Position;
            }
        }
    }
}
