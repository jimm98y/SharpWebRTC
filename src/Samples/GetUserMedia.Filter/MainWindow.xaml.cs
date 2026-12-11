using System.Windows;
using System.Windows.Media.Effects;

namespace Samples
{
    // a camera's video, filtered as it is shown, and snapshots of it
    public partial class MainWindow : Window
    {
        private readonly VideoCapture _camera = VideoCapture.Camera();
        private int _filter;

        public MainWindow()
        {
            InitializeComponent();
            Video.DataContext = _camera;
            Filter.SelectionChanged += (s, e) =>
            {
                _filter = Filter.SelectedIndex;
                Video.Effect = Canvas.Effect = _filter == 4 ? new BlurEffect { Radius = 10 } : null;
            };
            _camera.Process = (bgra, width, height) => Filters.Apply(bgra, _filter);
        }

        private void Snapshot(object sender, RoutedEventArgs e) => Canvas.Source = _camera.Source?.Snapshot();
    }
}
