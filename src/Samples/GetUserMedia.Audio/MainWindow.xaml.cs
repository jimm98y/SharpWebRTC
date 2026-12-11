using System.Windows;

namespace Samples
{
    // a microphone's sound, played on the speakers
    public partial class MainWindow : Window
    {
        private readonly Microphone _microphone = new Microphone();
        private readonly Speaker _speaker = new Speaker();

        public MainWindow()
        {
            InitializeComponent();
            _microphone.Frame += _speaker.Play;
            _microphone.Frame += pcm => Peers.Ui(() => Level.Value = _microphone.Level);
        }
    }
}
