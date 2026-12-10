using System.Windows;

namespace Samples
{
    // how long each negotiation takes when a track is added or removed, as the number of tracks grows
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;
        private readonly Stack<MediaTrack> _tracks = new();

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            _pc1.CreateDataChannel("data");
            await Time("call");
        }

        private async void Add(object sender, RoutedEventArgs e) => await AddOne();

        private async Task AddOne()
        {
            _tracks.Push(_pc1.AddTrack("audio", MediaDirection.SendOnly, Formats.Pcmu));
            await Time($"track added, {_tracks.Count} in all");
        }

        private async void Remove(object sender, RoutedEventArgs e)
        {
            if (_tracks.Count == 0)
                return;
            _tracks.Pop().Stop();
            await Time($"track removed, {_tracks.Count} in all");
        }

        private async void Repeat(object sender, RoutedEventArgs e)
        {
            for (int i = 0; i < 10; i++)
                await AddOne();
        }

        private async Task Time(string what)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Peers.Negotiate(_pc1, _pc2);
            Log.AppendText($"{what}: {clock.Elapsed.TotalMilliseconds:F1} ms\n");
        }
    }
}
