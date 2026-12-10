using SharpMediaFoundationInterop;
using System.Windows;

namespace Samples
{
    // a camera or a screen, chosen from all of them, shown; and a tone played on the chosen audio output
    public partial class MainWindow : Window
    {
        private VideoCapture _video;

        public MainWindow()
        {
            InitializeComponent();
            var screens = MediaDevices.GetScreens();
            Sources.ItemsSource = MediaDevices.GetCameras().Concat(screens);
            Speakers.ItemsSource = MediaDevices.GetAudioOutputs();
            Sources.SelectionChanged += (s, e) =>
            {
                var device = (MediaDevice)Sources.SelectedItem;
                _video?.Dispose();
                Video.DataContext = _video = screens.Contains(device) ? VideoCapture.Screen(device) : VideoCapture.Camera(device);
            };
            (Sources.SelectedIndex, Speakers.SelectedIndex) = (0, 0);
        }

        private void Tone(object sender, RoutedEventArgs e)
        {
            var speaker = new Speaker((MediaDevice)Speakers.SelectedItem);
            for (int frame = 0; frame < 10; frame++)
                speaker.Play(Tones.Sine(440, frame));
        }
    }
}
