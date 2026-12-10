using System.Windows;

namespace Samples
{
    // a microphone's raw sound processed with a low-pass filter before it is played
    public partial class MainWindow : Window
    {
        private readonly Microphone _microphone = new Microphone();
        private readonly Speaker _speaker = new Speaker();
        private double _filtered;

        public MainWindow()
        {
            InitializeComponent();
            bool lowPass = true;
            LowPass.Click += (s, e) => lowPass = LowPass.IsChecked == true;
            _microphone.Frame += pcm =>
            {
                var processed = (byte[])pcm.Clone();
                for (int i = 0; lowPass && i < processed.Length; i += 2)
                {
                    // a one-pole filter at about 500 Hz
                    _filtered += 0.3 * ((short)(processed[i] | (processed[i + 1] << 8)) - _filtered);
                    (processed[i], processed[i + 1]) = ((byte)(short)_filtered, (byte)((short)_filtered >> 8));
                }
                _speaker.Play(processed);
                double level = Pcm.Level(processed);
                Peers.Ui(() => Level.Value = level);
            };
        }
    }
}
