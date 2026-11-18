using System.Windows;

namespace Samples
{
    // a camera's video, encoded of H.264 and recorded to an MP4 file, played back
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();
        private readonly string _file = Path.Combine(AppContext.BaseDirectory, "recorded.mp4");
        private VideoEncoder _encoder;
        private Mp4Recorder _recorder;

        public MainWindow()
        {
            InitializeComponent();
            Video.DataContext = _camera;
        }

        private void Record(object sender, RoutedEventArgs e)
        {
            Recorded.Close();
            _recorder = new Mp4Recorder(_file);
            _encoder = new VideoEncoder();
            _encoder.Encoded += _recorder.Add;
            _camera.Frame += _encoder.Encode;
        }

        private void Stop(object sender, RoutedEventArgs e)
        {
            _camera.Frame -= _encoder.Encode;
            _recorder.Dispose();
        }

        private void Play(object sender, RoutedEventArgs e)
        {
            Recorded.Source = new Uri(_file);
            Recorded.Play();
        }
    }
}
