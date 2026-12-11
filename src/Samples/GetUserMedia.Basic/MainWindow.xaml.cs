using System.Windows;

namespace Samples
{
    // a camera's video, shown
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private void Open(object sender, RoutedEventArgs e) => Video.DataContext = VideoCapture.Camera();
    }
}
