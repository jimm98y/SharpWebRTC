using System.Windows;

namespace Samples
{
    // an MP4 file's video played, and the played video streamed to another view
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            var player = new VideoReceiver();
            var stream = new FrameRelay();
            new Mp4Video().AccessUnit += (au, length, timestamp) => player.Decode(au, length, "H264", timestamp);
            player.Frame += stream.Push;
            (Source.DataContext, Target.DataContext) = (player, stream);
        }
    }
}
