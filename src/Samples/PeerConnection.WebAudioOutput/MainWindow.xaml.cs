using System.Windows;

namespace Samples
{
    // a microphone's sound received on a peer connection and processed (gain, a low-pass filter) before it is played
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var audio = new AudioSender(pc1, pc1.AddTrack("audio", MediaDirection.SendOnly, Formats.Pcmu));
            var received = new AudioReceiver(pc2, speaker: new Speaker());
            double gain = 1, filtered = 0;
            bool lowPass = false;
            Gain.ValueChanged += (s, a) => gain = Gain.Value;
            LowPass.Click += (s, a) => lowPass = LowPass.IsChecked == true;
            received.Process = pcm =>
            {
                for (int i = 0; i < pcm.Length; i += 2)
                {
                    double sample = (short)(pcm[i] | (pcm[i + 1] << 8)) * gain;
                    // a one-pole filter at about 500 Hz
                    filtered += 0.3 * (sample - filtered);
                    int result = (int)Math.Clamp(lowPass ? filtered : sample, short.MinValue, short.MaxValue);
                    (pcm[i], pcm[i + 1]) = ((byte)result, (byte)(result >> 8));
                }
            };
            received.Frame += pcm => Peers.Ui(() => Level.Value = received.Level);
            await Peers.Negotiate(pc1, pc2);
            new Microphone().Frame += audio.Send;
        }
    }
}
