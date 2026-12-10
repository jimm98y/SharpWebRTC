using System.Windows;

namespace Samples
{
    // an offer and an answer shown and edited by hand before the other side applies them
    public partial class MainWindow : Window
    {
        private PeerConnection _pc1, _pc2;

        public MainWindow() => InitializeComponent();

        private async void CreateOffer(object sender, RoutedEventArgs e)
        {
            (_pc1, _pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(_pc1, _pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            VideoCapture.Camera().Frame += video.Send;
            Remote.DataContext = new VideoReceiver(_pc2);
            Offer.Text = await _pc1.CreateOfferAsync();
        }

        private async void CreateAnswer(object sender, RoutedEventArgs e) => Answer.Text = await _pc2.CreateAnswerAsync(Offer.Text);

        private void SetAnswer(object sender, RoutedEventArgs e) => _pc1.SetAnswer(Answer.Text);
    }
}
