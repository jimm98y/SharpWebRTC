using SharpICE;
using SharpWebRTC;
using System.Net;
using System.Net.Sockets;
using System.Windows;

namespace Samples
{
    public static class Peers
    {
        /// <summary>
        /// Creates a peer connection that uses only this machine's loopback, which is all two connections in one app, or two
        /// apps on one machine, need; it uses the codecs in <see cref="VideoCodecs"/>.
        /// </summary>
        public static PeerConnection Create(PeerConnectionOptions options = null)
        {
            options ??= new PeerConnectionOptions();
            VideoCodecs.Apply(options);
            options.Ice ??= new IceAgentOptions();
            options.Ice.IncludeLoopback = true;
            options.Ice.AddressFilter ??= address => IPAddress.IsLoopback(address) && address.AddressFamily == AddressFamily.InterNetwork;
            return new PeerConnection(options);
        }

        /// <summary>Exchanges an offer from one and the answer from the other.</summary>
        public static async Task Negotiate(PeerConnection offerer, PeerConnection answerer)
        {
            string offer = await offerer.CreateOfferAsync();
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offer));
        }

        /// <summary>Lets each renegotiate with the other whenever it needs to, one negotiation at a time.</summary>
        public static void Renegotiate(PeerConnection a, PeerConnection b)
        {
            var turn = new SemaphoreSlim(1);
            async Task Take(PeerConnection offerer, PeerConnection answerer)
            {
                await turn.WaitAsync();
                try
                {
                    await Negotiate(offerer, answerer);
                }
                finally
                {
                    turn.Release();
                }
            }
            a.NegotiationNeeded += async (s, e) => await Take(a, b);
            b.NegotiationNeeded += async (s, e) => await Take(b, a);
        }

        /// <summary>Runs an action on the UI thread.</summary>
        public static void Ui(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);
    }

    /// <summary>
    /// Signaling between two instances of an app over TCP on the loopback: the first to start listens, and the second
    /// connects and makes the offer. Each message is a string.
    /// </summary>
    public sealed class Signaling : IDisposable
    {
        private readonly TcpClient _client;
        private readonly BinaryWriter _writer;

        private Signaling(TcpClient client, bool isFirst)
        {
            _client = client;
            IsFirst = isFirst;
            _writer = new BinaryWriter(client.GetStream());
            new Thread(() =>
            {
                var reader = new BinaryReader(client.GetStream());
                try
                {
                    while (true)
                    {
                        // the handlers are read after the message arrives, so handlers subscribed while it waited get it too
                        string message = reader.ReadString();
                        Received?.Invoke(message);
                    }
                }
                catch (Exception) { Closed?.Invoke(); }
            }) { IsBackground = true }.Start();
        }

        public bool IsFirst { get; }

        /// <summary>Raised for each message on a dedicated thread.</summary>
        public event Action<string> Received;

        public event Action Closed;

        public static async Task<Signaling> ConnectAsync(int port = 47000)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                return new Signaling(client, false);
            }
            catch (SocketException)
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                var accepted = await listener.AcceptTcpClientAsync();
                listener.Stop();
                return new Signaling(accepted, true);
            }
        }

        public void Send(string message)
        {
            lock (_writer)
                _writer.Write(message);
        }

        /// <summary>
        /// Negotiates a peer connection over this channel; attach it once its tracks are added. The second instance sends
        /// the first offer, and either sends an offer whenever it needs to renegotiate; each offer is answered, and each
        /// message that is not SDP goes to <paramref name="other"/>.
        /// </summary>
        public async void Attach(PeerConnection pc, Action<string> other = null)
        {
            Received += async message =>
            {
                if (message.StartsWith("offer:"))
                    Send("answer:" + await pc.CreateAnswerAsync(message.Substring(6)));
                else if (message.StartsWith("answer:"))
                    pc.SetAnswer(message.Substring(7));
                else
                    other?.Invoke(message);
            };
            pc.NegotiationNeeded += async (s, e) => Send("offer:" + await pc.CreateOfferAsync());
            if (!IsFirst)
                Send("offer:" + await pc.CreateOfferAsync());
        }

        public void Dispose() => _client.Dispose();
    }
}
