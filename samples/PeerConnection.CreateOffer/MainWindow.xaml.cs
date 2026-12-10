using System.Windows;

namespace Samples
{
    // the offer for the chosen tracks and data channel
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void CreateOffer(object sender, RoutedEventArgs e)
        {
            using var pc = Peers.Create();
            for (int i = 0; i < int.Parse(AudioTracks.Text); i++)
                pc.AddTrack("audio", Formats.Pcmu, Formats.Pcma);
            for (int i = 0; i < int.Parse(VideoTracks.Text); i++)
                pc.AddTrack("video", Formats.H264, Formats.H265, Formats.AV1, Formats.VP9);
            if (Data.IsChecked == true)
                pc.CreateDataChannel("data");
            Offer.Text = await pc.CreateOfferAsync();
        }
    }
}
