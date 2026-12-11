using SharpMediaFoundationInterop.Input;
using System.Windows;

namespace Samples
{
    // a camera's exposure - and focus - set, or left to the camera
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            var camera = VideoCapture.Camera();
            camera.Bind(Exposure, CameraProperty.Exposure, AutoExposure);
            camera.Bind(FocusSlider, CameraProperty.Focus, AutoFocus);
            Video.DataContext = camera;
        }
    }
}
