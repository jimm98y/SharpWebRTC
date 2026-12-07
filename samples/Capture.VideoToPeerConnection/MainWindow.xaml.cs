using System.Windows;

namespace Samples
{
    // an MP4 file's video played, and sent as it is - not encoded again - to a peer connection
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
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var track = pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264);
            (Source.DataContext, Target.DataContext) = (player, new VideoReceiver(pc2));
            await Peers.Negotiate(pc1, pc2);
            var packetizer = new H26xPacketizer(pc1, track, "H264");
            new Mp4Video().AccessUnit += (au, length, timestamp) =>
            {
                player.Decode(au, length, "H264", timestamp);
                packetizer.Send(au.AsSpan(0, length), timestamp, track.Formats[0].PayloadType);
            };
        }
    }
}
