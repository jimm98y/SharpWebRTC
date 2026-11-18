using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>The RTP header extensions negotiated (RFC 8285), and those of the packets sent: the MID and the transport-wide sequence number.</summary>
    [TestClass]
    public class TestExtensions
    {
        [TestMethod]
        public async Task SentPacketsCarryTheExtensionsNegotiated()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            string offer = await offerer.CreateOfferAsync();
            StringAssert.Contains(offer, "a=extmap:1 urn:ietf:params:rtp-hdrext:sdes:mid\r\n");
            StringAssert.Contains(offer, "a=extmap:3 " + RtpExtensions.TransportSequence + "\r\n");
            string answer = await answerer.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "a=extmap:3 " + RtpExtensions.TransportSequence + "\r\n");
            offerer.SetAnswer(answer);
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentQueue<(string Mid, ushort Transport, byte[] Payload)>();
            answerer.RtpPacketReceived += (s, e) =>
            {
                var packet = new ReadOnlySpan<byte>(e.Buffer, 0, e.Count);
                Assert.IsTrue(RtpHeader.TryFindExtension(packet, 1, out var mid));
                Assert.IsTrue(RtpHeader.TryFindExtension(packet, 3, out var transport));
                received.Enqueue((System.Text.Encoding.ASCII.GetString(mid.ToArray()), (ushort)(transport[0] << 8 | transport[1]), packet.Slice(e.PayloadOffset, e.PayloadCount).ToArray()));
            };
            for (int i = 0; i < 3; i++)
                Assert.IsTrue(offerer.SendRtp(video, new byte[] { 1, 2, (byte)i }, (uint)(3000 * i), true, 96));
            await TestPeers.Until(() => received.Count == 3, "the packets");
            var packets = received.ToArray();
            Assert.IsTrue(packets.All(p => p.Mid == "0"));
            Assert.AreEqual(1, (ushort)(packets[1].Transport - packets[0].Transport), "numbered of the transport");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 2 }, packets[2].Payload, "after the extensions");
        }

        [TestMethod]
        public async Task KeepsTheIdsOfThePeersOffer()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            // as Chrome numbers them
            string offer = (await offerer.CreateOfferAsync()).Replace("a=extmap:1 ", "a=extmap:4 ").Replace("a=extmap:3 ", "a=extmap:9 ");
            offerer.SetAnswer((await answerer.CreateAnswerAsync(offer)).Replace("a=extmap:4 ", "a=extmap:1 ").Replace("a=extmap:9 ", "a=extmap:3 "));
            await TestPeers.Until(() => answerer.State == PeerConnectionState.Connected, "the answerer to connect");

            // its own offer, after: of the IDs negotiated
            answerer.AddTrack("audio", new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 });
            string again = await answerer.CreateOfferAsync();
            StringAssert.Contains(again, "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid\r\n");
            StringAssert.Contains(again, "a=extmap:9 " + RtpExtensions.TransportSequence + "\r\n");
        }
    }

    internal static class TestPeers
    {
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        public static async Task Until(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"Timed out waiting for {what}.");
                await Task.Delay(20);
            }
        }
    }
}
