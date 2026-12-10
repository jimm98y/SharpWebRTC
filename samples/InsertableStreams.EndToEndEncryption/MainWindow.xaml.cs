using System.Windows;

namespace Samples
{
    // each encoded frame encrypted before it is sent (XOR with a key, leaving its NAL unit headers in the clear) and decrypted as it is received
    public partial class MainWindow : Window
    {
        public MainWindow() => InitializeComponent();

        private async void Call(object sender, RoutedEventArgs e)
        {
            var (pc1, pc2) = (Peers.Create(), Peers.Create());
            var video = new VideoSender(pc1, pc1.AddTrack("video", MediaDirection.SendOnly, Formats.H264));
            var received = new VideoReceiver(pc2);
            var middlebox = new VideoReceiver();
            byte[] key = System.Text.Encoding.UTF8.GetBytes(Key.Text);
            bool decrypt = true;
            Decrypt.Click += (s, a) => decrypt = Decrypt.IsChecked == true;
            video.Encoder.Transform = (au, length) => Xor(au, length, key);
            video.Encoder.Encoded += (au, length, timestamp) => middlebox.Decode(au.AsSpan(0, length).ToArray(), length, "H264", timestamp);
            received.Transform = (au, length) => { if (decrypt) Xor(au, length, key); };
            (Received.DataContext, Middlebox.DataContext) = (received, middlebox);
            await Peers.Negotiate(pc1, pc2);
            VideoCapture.Camera().Frame += video.Send;
        }

        // encrypts each slice NAL unit except its start code and first bytes; the parameter sets, and where each unit starts, stay in the clear
        private static void Xor(byte[] au, int length, byte[] key)
        {
            for (int i = 0, start = int.MaxValue, k = 0; i < length; i++)
            {
                // a start code: 00 00 01, or 00 00 00 01
                int code = i + 3 < length && au[i] == 0 && au[i + 1] == 0 ? (au[i + 2] == 1 ? 3 : au[i + 2] == 0 && au[i + 3] == 1 ? 4 : 0) : 0;
                if (code > 0 && i + code < length)
                {
                    int type = au[i + code] & 0x1F;
                    start = type == 1 || type == 5 ? i + code + 10 : int.MaxValue;
                    (i, k) = (i + code, 0);
                }
                else if (i >= start)
                {
                    au[i] ^= key[k++ % key.Length];
                }
            }
        }
    }
}
