using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>The stats of two connections: what each sent and received, the lost packets resent, the round trip, and the data channels.</summary>
    [TestClass]
    public class TestStats
    {
        [TestMethod]
        public async Task TellOfWhatWasSentAndReceived()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling), ReportInterval = TimeSpan.FromMilliseconds(200) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled), ReportInterval = TimeSpan.FromMilliseconds(200) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            var chat = offerer.CreateDataChannel("chat");
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            int received = 0;
            answerer.RtpPacketReceived += (s, e) => Interlocked.Increment(ref received);
            int sent = 0;
            var dropped = new ConcurrentDictionary<ushort, bool>();
            offerer.DropOutgoing = sequence => (Interlocked.Increment(ref sent) == 4 || sent == 9) && dropped.TryAdd(sequence, true);
            for (int i = 0; i < 20; i++)
                Assert.IsTrue(offerer.SendRtp(video, new byte[100], (uint)(i * 3000), true, 96));
            await TestPeers.Until(() => Volatile.Read(ref received) == 20, "every packet");
            await TestPeers.Until(() => chat.State == SharpSCTP.DataChannels.DataChannelState.Open, "the channel");
            chat.Send("hello");

            // once a report has gone each way since: the round trip, and what the reports contain
            await TestPeers.Until(() => offerer.GetStats().RoundTripTime.HasValue && answerer.GetStats().Inbound.Any(i => i.Jitter >= TimeSpan.Zero && i.PacketsReceived == 20), "a report each way");
            var receiving = answerer.GetStats();
            Assert.AreEqual(0, offerer.GetStats().PacedPackets, "of every packet sent, none held");
            var inbound = receiving.Inbound.Single(i => i.Ssrc == video.LocalSsrc);
            Assert.AreEqual(answerer.Tracks.Single(t => t.Kind == "video"), inbound.Track);
            Assert.AreEqual(20, inbound.PacketsReceived);
            Assert.AreEqual(2000, inbound.BytesReceived);
            Assert.AreEqual(2, inbound.RetransmittedPacketsReceived);
            Assert.IsTrue(inbound.NacksSent >= 1);
            Assert.AreEqual(0, inbound.PacketsLost, "of all recovered");
            Assert.IsNotNull(inbound.LastPacketReceived);
            Assert.IsNotNull(receiving.LocalCandidate);

            var sending = offerer.GetStats();
            var outbound = sending.Outbound.Single();
            Assert.AreEqual((video.LocalSsrc, 20L, 2000L, 2L), (outbound.Ssrc, outbound.PacketsSent, outbound.BytesSent, outbound.RetransmittedPacketsSent));
            Assert.IsTrue(outbound.NacksReceived >= 1);
            Assert.IsTrue(outbound.RoundTripTime.Value < TimeSpan.FromSeconds(1));
            Assert.AreEqual(sending.EstimatedBitrate, offerer.EstimatedBitrate);
            Assert.IsTrue(offerer.RoundTripTime.Value < TimeSpan.FromSeconds(1) && offerer.PacedPackets == 0, "of no stats made too");
            var channel = sending.DataChannels.Single();
            Assert.AreEqual(("chat", 1L, 5L), (channel.Label, channel.MessagesSent, channel.BytesSent));
        }
    }
}
