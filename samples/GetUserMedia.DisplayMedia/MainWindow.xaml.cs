using SharpMediaFoundationInterop;
using System.Windows;

namespace Samples
{
    // a screen captured, shown
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Screens.ItemsSource = MediaDevices.GetScreens();
            Screens.SelectedIndex = 0;
        }

        private void Start(object sender, RoutedEventArgs e) => Video.DataContext = VideoCapture.Screen((MediaDevice)Screens.SelectedItem);
    }
}
