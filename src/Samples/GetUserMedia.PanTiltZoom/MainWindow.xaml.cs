using SharpMediaFoundationInterop.Input;
using System.Windows;

namespace Samples
{
    // a camera's pan, tilt and zoom, set with sliders; each slider is disabled if the camera lacks that control
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            var camera = VideoCapture.Camera();
            camera.Bind(Pan, CameraProperty.Pan);
            camera.Bind(Tilt, CameraProperty.Tilt);
            camera.Bind(Zoom, CameraProperty.Zoom);
            Video.DataContext = camera;
        }
    }
}
