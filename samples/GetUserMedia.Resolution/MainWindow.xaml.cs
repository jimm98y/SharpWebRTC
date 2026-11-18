using System.Windows;

namespace Samples
{
    // a camera opened in the largest of its sizes no larger than the one chosen
    public partial class MainWindow : Window
    {
        private VideoCapture _camera;

        public MainWindow() => InitializeComponent();

        private void Open(object sender, RoutedEventArgs e)
        {
            var size = ((string)((FrameworkElement)sender).Tag).Split('x').Select(uint.Parse).ToArray();
            _camera?.Dispose();
            DataContext = _camera = VideoCapture.Camera(maxWidth: size[0], maxHeight: size[1]);
        }
    }
}
