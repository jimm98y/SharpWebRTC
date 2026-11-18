using SharpMediaFoundationInterop.Input;
using System.Windows;

namespace Samples
{
    // a camera's pan, tilt and zoom, of sliders - each disabled of a camera without it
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
