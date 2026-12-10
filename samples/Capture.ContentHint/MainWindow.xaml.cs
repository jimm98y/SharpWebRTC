using System.Windows;

namespace Samples
{
    // a video sent twice at a low bitrate: once for motion, keeping its frame rate with a smaller picture; once for detail, keeping its picture size with fewer frames
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            Start();
        }

        private async void Start()
        {
            var player = new VideoReceiver();
            new Mp4Video().AccessUnit += (au, length, timestamp) => player.Decode(au, length, "H264", timestamp);
            var motion = await Call(Motion, 30);
            var detail = await Call(Detail, 5);
            long frames = 0;
            player.Frame += (bgra, width, height) =>
            {
                int half = width / 2 & ~15, halfHeight = height / 2 & ~15;
                motion.Send(Frames.Resize(bgra, width, height, half, halfHeight), half, halfHeight);
                if (frames++ % 6 == 0)
                    detail.Send(bgra, width, height);
            };
        }

        private static async Task<VideoSender> Call(FrameworkElement view, uint fps)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var sender = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            (sender.Encoder.Bitrate, sender.Encoder.Fps) = (300_000, fps);
            view.DataContext = new VideoReceiver(pc2);
            await Peers.Negotiate(pc1, pc2);
            return sender;
        }
    }
}
