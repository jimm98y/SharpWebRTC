using System.Collections.Concurrent;
using System.Windows;

namespace Samples
{
    // two peers that each negotiate whenever they need to, including glare: the impolite peer ignores an offer that collides with its own, and the polite peer rolls its own back and answers
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();
        private readonly PeerConnection _pc1 = Peers.Create(), _pc2 = Peers.Create();
        private readonly ConcurrentDictionary<PeerConnection, SemaphoreSlim> _operations = new();
        private readonly SemaphoreSlim _channel = new SemaphoreSlim(1);

        public MainWindow()
        {
            InitializeComponent();
            (Remote1.DataContext, Remote2.DataContext) = (new VideoReceiver(_pc1), new VideoReceiver(_pc2));
            Start();
        }

        private async void Start()
        {
            // the app starts the first negotiation itself, for a data channel; each later one is started by the peer that needs it
            _pc1.CreateDataChannel("chat");
            await Peers.Negotiate(_pc1, _pc2);
            Negotiate(_pc1, _pc2, "peer 1", polite: false);
            Negotiate(_pc2, _pc1, "peer 2", polite: true);
            Write("connected: add video to either, or both at once");
        }

        private void Negotiate(PeerConnection pc, PeerConnection other, string name, bool polite)
        {
            pc.NegotiationNeeded += async (s, e) =>
            {
                string offer;
                using (await Operations(pc))
                {
                    // while an offer or an answer is under way, negotiation is needed again once it is done
                    if (pc.SignalingState != SignalingState.Stable)
                        return;
                    offer = await pc.CreateOfferAsync();
                }
                Write($"{name} offers");
                // the signaling channel carries one message at a time, in order
                await _channel.WaitAsync();
                try
                {
                    string answer;
                    using (await Operations(other))
                    {
                        // in a collision, the impolite peer ignores the offer and the polite peer rolls back to accept it
                        if (other.SignalingState != SignalingState.Stable)
                        {
                            if (polite)
                            {
                                Write($"glare: peer 1, impolite, ignores {name}'s offer");
                                return;
                            }
                            Write("glare: peer 2, polite, rolls its own offer back");
                            other.Rollback();
                        }
                        answer = await other.CreateAnswerAsync(offer);
                    }
                    using (await Operations(pc))
                    {
                        // if its offer has been rolled back since, the answer is for nothing and is dropped
                        if (pc.SignalingState == SignalingState.HaveLocalOffer)
                            pc.SetAnswer(answer);
                    }
                    Write($"{name}'s offer answered");
                }
                finally
                {
                    _channel.Release();
                }
            };
        }

        // runs a peer's operations one at a time: an offer, an answer, a rollback
        private async Task<IDisposable> Operations(PeerConnection pc)
        {
            var turn = _operations.GetOrAdd(pc, _ => new SemaphoreSlim(1));
            await turn.WaitAsync();
            return new Turn(turn);
        }

        private sealed class Turn(SemaphoreSlim turn) : IDisposable
        {
            public void Dispose() => turn.Release();
        }

        private void Add(PeerConnection pc) => _camera.Frame += new VideoSender(pc, pc.AddTrack("video", MediaDirection.SendOnly, Formats.H264)).Send;

        private void Add1(object sender, RoutedEventArgs e) => Add(_pc1);

        private void Add2(object sender, RoutedEventArgs e) => Add(_pc2);

        private void AddBoth(object sender, RoutedEventArgs e)
        {
            Add(_pc1);
            Add(_pc2);
        }

        private void Write(string line) => Peers.Ui(() => Log.AppendText(line + "\n"));
    }
}
