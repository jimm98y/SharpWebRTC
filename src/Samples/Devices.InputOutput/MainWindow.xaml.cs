using SharpMediaFoundationInterop;
using System.Windows;

namespace Samples
{
    // the chosen camera shown, and the chosen microphone played on the chosen speaker
    public partial class MainWindow : Window
    {
        private VideoCapture _camera;
        private Microphone _microphone;
        private Speaker _speaker;

        public MainWindow()
        {
            InitializeComponent();
            (Cameras.ItemsSource, Microphones.ItemsSource, Speakers.ItemsSource) = (MediaDevices.GetCameras(), MediaDevices.GetAudioInputs(), MediaDevices.GetAudioOutputs());
            Cameras.SelectionChanged += (s, e) =>
            {
                _camera?.Dispose();
                Video.DataContext = _camera = VideoCapture.Camera((MediaDevice)Cameras.SelectedItem);
            };
            Microphones.SelectionChanged += (s, e) => Play();
            Speakers.SelectionChanged += (s, e) => Play();
            (Cameras.SelectedIndex, Microphones.SelectedIndex, Speakers.SelectedIndex) = (0, 0, 0);
        }

        private void Play()
        {
            _microphone?.Dispose();
            _speaker?.Dispose();
            _speaker = new Speaker((MediaDevice)Speakers.SelectedItem);
            _microphone = new Microphone((MediaDevice)Microphones.SelectedItem);
            _microphone.Frame += _speaker.Play;
        }
    }
}
