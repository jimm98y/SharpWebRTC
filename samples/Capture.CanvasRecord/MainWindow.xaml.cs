using System.Windows;

namespace Samples
{
    // what is drawn on a canvas, encoded as H.264, recorded to an MP4 file and played back
    public partial class MainWindow : Window
    {
        private readonly string _file = Path.Combine(AppContext.BaseDirectory, "canvas.mp4");
        private CanvasCapture _canvas;
        private Mp4Recorder _recorder;

        public MainWindow() => InitializeComponent();

        private void Record(object sender, RoutedEventArgs e)
        {
            Recorded.Close();
            _recorder = new Mp4Recorder(_file);
            var encoder = new VideoEncoder();
            encoder.Encoded += _recorder.Add;
            _canvas = new CanvasCapture(Canvas);
            _canvas.Frame += encoder.Encode;
        }

        private void Stop(object sender, RoutedEventArgs e)
        {
            _canvas.Stop();
            _recorder.Dispose();
        }

        private void Play(object sender, RoutedEventArgs e)
        {
            Recorded.Source = new Uri(_file);
            Recorded.Play();
        }
    }
}
