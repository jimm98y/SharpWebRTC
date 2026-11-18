using System.Windows;

namespace Samples
{
    // an MP4 file's video played, and what is played streamed to another view
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            var player = new VideoReceiver();
            var stream = new FrameRelay();
            new Mp4Video().AccessUnit += (au, length, timestamp) => player.Decode(au, length, false, timestamp);
            player.Frame += stream.Push;
            (Source.DataContext, Target.DataContext) = (player, stream);
        }
    }
}
