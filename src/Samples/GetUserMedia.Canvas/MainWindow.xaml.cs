using System.Windows;

namespace Samples
{
    // a snapshot of a camera's video, drawn on an image
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();

        public MainWindow()
        {
            InitializeComponent();
            Video.DataContext = _camera;
        }

        private void Snapshot(object sender, RoutedEventArgs e) => Canvas.Source = _camera.Source?.Snapshot();
    }
}
