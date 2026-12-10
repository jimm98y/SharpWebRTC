using System.Windows;

namespace Samples
{
    // DTMF tones sent as telephone events (RFC 4733) along with a microphone's sound, and the tones received shown
    public partial class MainWindow : Window
    {
        private const string Events = "0123456789*#ABCD";
        private PeerConnection _pc1;
        private MediaTrack _track;
        private uint _last;

        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            // accept telephone events as well as sound; they are not accepted by default
            var options = new PeerConnectionOptions { AcceptFormat = (kind, format) => format.Name is "PCMU" or "telephone-event" };
            var pc2 = Peers.Create(options);
            _pc1 = Peers.Create();
            _track = _pc1.AddTrack("audio", MediaDirection.SendOnly, Formats.Pcmu, Formats.TelephoneEvent);
            var audio = new AudioSender(_pc1, _track);
            new AudioReceiver(pc2, speaker: new Speaker());
            pc2.RtpPacketReceived += (s, a) =>
            {
                // show each event once, at its end, which is sent three times
                if (a.Format?.Name == "telephone-event" && (a.Buffer[a.PayloadOffset + 1] & 0x80) != 0 && a.Timestamp != _last)
                {
                    _last = a.Timestamp;
                    char tone = Events[a.Buffer[a.PayloadOffset] & 15];
                    Peers.Ui(() => Received.Text += tone);
                }
            };
            await Peers.Negotiate(_pc1, pc2);
            new Microphone().Frame += audio.Send;
        }

        private async void SendTones(object sender, RoutedEventArgs e)
        {
            int payloadType = _track.Formats.First(f => f.Name == "telephone-event").PayloadType;
            uint timestamp = 0;
            foreach (char tone in Tones.Text)
            {
                Sent.Text += tone;
                if (Events.IndexOf(tone) < 0)
                {
                    await Task.Delay(2000); // a comma means a pause
                    continue;
                }
                // 100 ms per tone, one packet every 20 ms, the last three marking its end
                timestamp += 8000;
                for (int i = 1; i <= 7; i++)
                {
                    ushort duration = (ushort)(Math.Min(i, 5) * 160);
                    byte flags = (byte)((i >= 5 ? 0x80 : 0) | 10);
                    _pc1.SendRtp(_track, new byte[] { (byte)Events.IndexOf(tone), flags, (byte)(duration >> 8), (byte)duration }, timestamp, i == 1, payloadType);
                    await Task.Delay(20);
                }
                await Task.Delay(70);
            }
        }
    }
}
