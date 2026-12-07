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
        /// A peer connection of this machine's loopback alone, as two of one app, or two apps of one machine, connect: of the
        /// codecs of <see cref="VideoCodecs"/>.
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

        /// <summary>The offer of one and the answer of the other, exchanged.</summary>
        public static async Task Negotiate(PeerConnection offerer, PeerConnection answerer)
        {
            string offer = await offerer.CreateOfferAsync();
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offer));
        }

        /// <summary>Each negotiating again with the other, as it needs to: one at a time.</summary>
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

        /// <summary>Runs on the UI's thread.</summary>
        public static void Ui(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);
    }

    /// <summary>
    /// Two instances of an app signaling each other over TCP of the loopback: the first to start listens, the second connects
    /// and offers. Each message a string.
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
                        // read before the handlers are: of those subscribed while it waited too
                        string message = reader.ReadString();
                        Received?.Invoke(message);
                    }
                }
                catch (Exception) { Closed?.Invoke(); }
            }) { IsBackground = true }.Start();
        }

        public bool IsFirst { get; }

        /// <summary>Of each message, on a thread of its own.</summary>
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
        /// A peer connection negotiated of it, attached once its tracks are added: the second instance's offer sent, and an
        /// offer of either as it needs to negotiate again; each answered, and each message not of SDP to
        /// <paramref name="other"/>.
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
