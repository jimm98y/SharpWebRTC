using System.Windows;

namespace Samples
{
    // a tone generated in the app, with the microphone optionally mixed in, sent on a peer connection, and the received sound played
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var audio = new AudioSender(pc1, pc1.AddTrack("audio", MediaDirection.SendOnly, Formats.Pcmu));
            var received = new AudioReceiver(pc2, speaker: new Speaker());
            received.Frame += pcm => Peers.Ui(() => Level.Value = received.Level);
            await Peers.Negotiate(pc1, pc2);
            double frequency = Frequency.Value, phase = 0;
            bool mix = false;
            Frequency.ValueChanged += (s, a) => frequency = Frequency.Value;
            AddMicrophone.Click += (s, a) => mix = AddMicrophone.IsChecked == true;
            byte[] microphone = new byte[Pcm.FrameBytes];
            new Microphone().Frame += pcm => microphone = (byte[])pcm.Clone();
            new AudioGenerator(i =>
            {
                // the tone, keeping its phase continuous as the frequency changes, plus the microphone
                var frame = new byte[Pcm.FrameBytes];
                for (int n = 0; n < Pcm.FrameSamples; n++)
                {
                    phase += 2 * Math.PI * frequency / Pcm.SampleRate;
                    int sample = (int)(0.2 * 32767 * Math.Sin(phase)) + (mix ? (short)(microphone[2 * n] | (microphone[2 * n + 1] << 8)) : 0);
                    sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
                    (frame[2 * n], frame[2 * n + 1]) = ((byte)sample, (byte)(sample >> 8));
                }
                return frame;
            }).Frame += audio.Send;
        }
    }
}
