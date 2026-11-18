using System.Windows;

namespace Samples
{
    // a call's states as they change: of signaling, of ICE and of the connection, of both peers
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            foreach (var (pc, name) in new[] { (pc1, "pc1"), (pc2, "pc2") })
            {
                Write($"{name} signaling: {pc.SignalingState}, connection: {pc.State}");
                pc.StateChanged += (s, state) => Write($"{name} connection: {state}");
            }
            pc1.AddTrack("audio", MediaDirection.SendOnly, Formats.Pcmu);
            string offer = await pc1.CreateOfferAsync();
            // the ICE agent, of the first offer or answer
            pc1.IceAgent.StateChanged += (s, state) => Write($"pc1 ICE: {state}");
            Write($"pc1 signaling: {pc1.SignalingState}, ICE: {pc1.IceAgent.State}");
            string answer = await pc2.CreateAnswerAsync(offer);
            pc2.IceAgent.StateChanged += (s, state) => Write($"pc2 ICE: {state}");
            Write($"pc2 signaling: {pc2.SignalingState}, ICE: {pc2.IceAgent.State}");
            pc1.SetAnswer(answer);
            Write($"pc1 signaling: {pc1.SignalingState}");
        }

        private void Write(string line) => Peers.Ui(() => Log.AppendText($"{DateTime.Now:HH:mm:ss.fff} {line}\n"));
    }
}
