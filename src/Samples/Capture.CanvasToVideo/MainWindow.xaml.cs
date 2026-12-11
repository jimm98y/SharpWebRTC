using System.Windows;

namespace Samples
{
    // what is drawn on a canvas, streamed to a video view
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Video.DataContext = new CanvasCapture(Canvas);
        }
    }
}
