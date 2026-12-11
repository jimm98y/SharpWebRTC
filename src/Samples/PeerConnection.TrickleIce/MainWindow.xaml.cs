using SharpICE;
using System.Windows;

namespace Samples
{
    // the candidates from this machine's addresses, the STUN servers and a TURN server, shown as they are gathered
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Gather(object sender, RoutedEventArgs e)
        {
            var ice = new IceAgentOptions();
            ice.StunServers.AddRange(Stun.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (Turn.Text.Length > 0)
                ice.TurnServers.Add(new IceTurnServer { Uri = Turn.Text, Username = User.Text, Password = Password.Text });
            using var pc = new PeerConnection(new PeerConnectionOptions { Ice = ice });
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Candidates.Text = "";
            void Write(string line)
            {
                string text = $"{clock.ElapsedMilliseconds,6} ms  {line}\n";
                Peers.Ui(() => Candidates.AppendText(text));
            }
            pc.LocalCandidate += (s, c) => Write($"{c.Type,-6} {c.Transport} {c.Address}:{c.Port}  priority {c.Priority}");
            pc.AddTrack("audio", Formats.Pcmu);
            await pc.CreateOfferAsync();
            Write("done");
        }
    }
}
