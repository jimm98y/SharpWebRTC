using System.Windows;

namespace Samples
{
    // a microphone's volume: of each frame, averaged, and how much of it clips
    public partial class MainWindow : Window
    {
        private readonly Microphone _microphone = new Microphone();
        private double _slow;

        public MainWindow()
        {
            InitializeComponent();
            _microphone.Frame += pcm =>
            {
                double instant = _microphone.Level, clipped = 0;
                for (int i = 0; i < pcm.Length; i += 2)
                    clipped += Math.Abs((short)(pcm[i] | (pcm[i + 1] << 8))) > 32000 ? 2.0 / pcm.Length : 0;
                _slow = 0.95 * _slow + 0.05 * instant;
                Peers.Ui(() => (Instant.Value, Slow.Value, Clipping.Value) = (instant, _slow, clipped));
            };
        }
    }
}
