using SharpRTCP;
using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// A peer connection that offers to send, answered by one that receives, over this machine's loopback: its offer, the
    /// answer's formats and rejections, each track's RTP arriving as it was sent, its sender reports read and receiver reports
    /// sent back, a Picture Loss Indication reported, a NACK answered with the lost packet, and a BYE as it closes.
    /// </summary>
    [TestClass]
    public class TestSendingPeer
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        private static async Task Until(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"Timed out waiting for {what}.");
                await Task.Delay(20);
            }
        }

        private static PeerConnection Create(SharpICE.IceRole role, ConcurrentQueue<string> trace, string name) => new PeerConnection(new PeerConnectionOptions
        {
            Ice = TestOfferer.LoopbackIce(role),
            Trace = message => trace.Enqueue(name + ": " + message),
            ReportInterval = TimeSpan.FromMilliseconds(200),
        });

        private static RtpFormat H264() => new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000, Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f" };

        private static RtpFormat Opus() => new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2, Parameters = "minptime=10;useinbandfec=1" };

        private static async Task Connect(PeerConnection offerer, PeerConnection answerer, ConcurrentQueue<string> trace)
        {
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
        }

        [TestMethod]
        public async Task OffersItsTracksToSend()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            var video = offerer.AddTrack("video", H264());
            var audio = offerer.AddTrack("audio", Opus());

            var offer = SessionDescription.Parse(await offerer.CreateOfferAsync());

            Assert.AreEqual("0 1", offer.BundleGroup == null ? null : string.Join(" ", offer.BundleGroup));
            Assert.AreEqual(2, offer.Media.Count);
            var m = offer.Media[0];
            Assert.AreEqual("video", m.Kind);
            Assert.AreEqual("UDP/TLS/RTP/SAVPF", m.Protocol);
            Assert.AreEqual("sendonly", m.GetDirection(offer));
            Assert.AreEqual("actpass", m.GetAttribute("setup"));
            Assert.IsTrue(m.HasAttribute("rtcp-mux"));
            Assert.IsTrue(m.GetAttributes("candidate").Any(), "its candidates, gathered all");
            Assert.IsTrue(m.HasAttribute("end-of-candidates"));
            CollectionAssert.AreEquivalent(new[] { "nack", "nack pli", "ccm fir", "goog-remb", "transport-cc" }, m.GetFormats().First().Feedback);
            // for video, RTX for its format with a payload type of its own, and the SSRC for its retransmissions (RFC 4588)
            Assert.AreEqual("97 apt=96", m.GetAttributes("fmtp").Single(f => f.StartsWith("97 ")));
            StringAssert.StartsWith(m.GetAttribute("ssrc-group"), "FID " + video.LocalSsrc + " ");
            StringAssert.Contains(m.GetAttributes("ssrc").First(), video.LocalSsrc + " cname:");
            Assert.IsNotNull(m.GetAttribute("msid"));
            var a = offer.Media[1];
            Assert.AreEqual("opus", a.GetFormats().Single().Name);
            Assert.AreEqual(2, a.GetFormats().Single().Channels);
            CollectionAssert.AreEqual(new[] { "transport-cc" }, a.GetFormats().Single().Feedback, "of audio, transport-wide feedback alone");
            Assert.AreNotEqual(video.LocalSsrc, audio.LocalSsrc);

            // a track added while the offer is under way goes into the next offer
            var later = offerer.AddTrack("video", new RtpFormat { PayloadType = 98, Name = "VP8", ClockRate = 90000 });
            Assert.IsNull(later.Mid);
            Assert.AreEqual(SignalingState.HaveLocalOffer, offerer.SignalingState);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => offerer.CreateAnswerAsync("v=0"), "of its offer under way, it answers nothing");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => offerer.CreateOfferAsync(), "nor offers again");
        }

        [TestMethod]
        public async Task RefusesTracksOfOnePayloadTypeTwice()
        {
            using var offerer = new PeerConnection();
            offerer.AddTrack("video", H264());
            Assert.ThrowsExactly<ArgumentException>(() => offerer.AddTrack("audio", new RtpFormat { PayloadType = 96, Name = "opus", ClockRate = 48000 }));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new PeerConnection().CreateOfferAsync(), "of no tracks");
        }

        [TestMethod]
        public async Task MovesItsRtxOutOfTheWayOfALaterTrack()
        {
            using var offerer = new PeerConnection();
            offerer.AddTrack("video", H264());
            // 97 is the video's RTX until the audio takes it, as happens with a camera's payload types 96 and 97
            offerer.AddTrack("audio", new RtpFormat { PayloadType = 97, Name = "opus", ClockRate = 48000, Channels = 2 });
            var offer = SessionDescription.Parse(await offerer.CreateOfferAsync());
            Assert.AreEqual("98 apt=96", offer.Media[0].GetAttributes("fmtp").Single(f => f.Contains("apt=")));
            Assert.AreEqual("opus", offer.Media[1].GetFormats().Single(f => f.PayloadType == 97).Name);
            // once offered, the RTX payload type doesn't change
            Assert.ThrowsExactly<ArgumentException>(() => offerer.AddTrack("audio", new RtpFormat { PayloadType = 98, Name = "PCMU", ClockRate = 8000 }));
        }

        [TestMethod]
        public async Task SendsWhatTheAnswererReceives()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var audio = offerer.AddTrack("audio", Opus());
            var received = new ConcurrentQueue<(string Kind, int PayloadType, uint Ssrc, ushort Sequence, uint Timestamp, bool Marker, byte[] Payload)>();
            answerer.RtpPacketReceived += (s, e) => received.Enqueue((e.Track.Kind, e.PayloadType, e.Ssrc, e.SequenceNumber, e.Timestamp, e.Marker, e.Buffer.Skip(e.PayloadOffset).Take(e.PayloadCount).ToArray()));

            await Connect(offerer, answerer, trace);
            Assert.AreEqual(2, answerer.Tracks.Count);
            Assert.IsFalse(video.IsRejected);

            byte[] frame = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
            for (int i = 0; i < 10; i++)
                Assert.IsTrue(offerer.SendRtp(video, frame, 0, frame.Length, (uint)(3000 * i), i % 2 == 1, 96));
            byte[] sound = Enumerable.Repeat((byte)0x55, 120).ToArray();
            Assert.IsTrue(offerer.SendRtp(audio, sound, 960, false, 111));
            Assert.IsFalse(offerer.SendRtp(audio, sound, 960, false, 0), "of a payload type not of the track's");

            await Until(() => received.Count >= 11, "the packets to arrive");
            var videos = received.Where(p => p.Kind == "video").ToList();
            Assert.AreEqual(10, videos.Count);
            Assert.IsTrue(videos.All(p => p.Ssrc == video.LocalSsrc && p.PayloadType == 96 && p.Payload.SequenceEqual(frame)));
            for (int i = 1; i < videos.Count; i++)
                Assert.AreEqual((ushort)(videos[i - 1].Sequence + 1), videos[i].Sequence, "of sequence numbers one after another");
            Assert.AreEqual(3000u * 9, videos[9].Timestamp);
            Assert.IsTrue(videos[9].Marker);
            Assert.IsFalse(videos[8].Marker);
            var sent = received.Single(p => p.Kind == "audio");
            Assert.AreEqual(audio.LocalSsrc, sent.Ssrc);
            Assert.AreEqual(960u, sent.Timestamp);
            CollectionAssert.AreEqual(sound, sent.Payload);
            Assert.IsFalse(answerer.Tracks[0].IsSending);
            Assert.IsFalse(answerer.SendRtp(answerer.Tracks[0], sound, 0, false, 96), "a track that receives sends nothing");
        }

        [TestMethod]
        public async Task ReportsBothWays()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var senderReports = new ConcurrentQueue<SenderReport>();
            answerer.RtcpPacketReceived += (s, e) => { foreach (var report in e.SenderReports) senderReports.Enqueue(new SenderReport { SSRC = report.SSRC, NTPTimestamp = report.NTPTimestamp, RTPTimestamp = report.RTPTimestamp, PacketCount = report.PacketCount, OctetCount = report.OctetCount }); };
            var blocks = new ConcurrentQueue<ReportBlock>();
            offerer.RtcpPacketReceived += (s, e) => { foreach (var (reporter, block) in e.ReportBlocks) blocks.Enqueue(block); };

            await Connect(offerer, answerer, trace);
            byte[] frame = new byte[500];
            for (int i = 0; i < 20; i++)
                offerer.SendRtp(video, frame, (uint)(3000 * i), true, 96);

            await Until(() => senderReports.Any(r => r.SSRC == video.LocalSsrc && r.PacketCount == 20), "a sender report of the 20 packets");
            var report = senderReports.Last(r => r.SSRC == video.LocalSsrc);
            Assert.AreEqual(20u * 500, report.OctetCount);
            Assert.IsTrue(Math.Abs((report.NTPTime - DateTime.UtcNow).TotalSeconds) < 5, "of the wall clock");
            Assert.IsTrue(report.RTPTimestamp >= 3000u * 19, "of the last timestamp sent, or after it");

            await Until(() => blocks.Any(b => b.SSRC == video.LocalSsrc && b.LastSenderReport != 0), "a receiver report of the video, of the sender report");
        }

        [TestMethod]
        public async Task ToldOfAKeyFrameRequested()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var requested = new ConcurrentQueue<MediaTrack>();
            offerer.KeyFrameRequested += (s, track) => requested.Enqueue(track);

            await Connect(offerer, answerer, trace);
            offerer.SendRtp(video, new byte[100], 0, true, 96);
            await Until(() => answerer.Tracks[0].Ssrcs.Count == 1, "the answerer to learn the source");

            Assert.IsTrue(answerer.RequestKeyFrame(answerer.Tracks[0]));
            await Until(() => requested.Count == 1, "the Picture Loss Indication");
            Assert.AreSame(video, requested.Single());
            await Task.Delay(150);

            // a Full Intra Request (RFC 5104 4.3.1), with the media SSRC in its entry
            byte[] fir = new byte[20];
            fir[0] = 0x80 | 4;
            fir[1] = (byte)PacketType.PayloadFeedback;
            BinaryPrimitives.WriteUInt16BigEndian(fir.AsSpan(2), 4);
            BinaryPrimitives.WriteUInt32BigEndian(fir.AsSpan(4), 0x01020304);
            BinaryPrimitives.WriteUInt32BigEndian(fir.AsSpan(12), video.LocalSsrc);
            Assert.IsTrue(answerer.SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = 0x01020304 }), fir)));
            await Until(() => requested.Count == 2, "the Full Intra Request");

            // requested again and again: raised at most once per tenth of a second
            await Task.Delay(150);
            for (int i = 0; i < 20; i++)
                answerer.RequestKeyFrame(answerer.Tracks[0]);
            await Task.Delay(300);
            Assert.IsTrue(requested.Count <= 4, $"{requested.Count - 2} told of, of 20 asked");
        }

        [TestMethod]
        public async Task SendsAgainWhatTheAnswererMissed()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var sequences = new ConcurrentQueue<ushort>();
            answerer.RtpPacketReceived += (s, e) => sequences.Enqueue(e.SequenceNumber);

            // the answerer sends no NACKs of its own, so the only NACK is the test's, below
            offerer.SetAnswer(await answerer.CreateAnswerAsync((await offerer.CreateOfferAsync()).Replace("a=rtcp-fb:96 nack\r\n", "")));
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));
            // the third and the fifth packets are lost on the way
            ushort first = 0;
            int sent = 0;
            offerer.DropOutgoing = sequence =>
            {
                if (sent++ == 0)
                    first = sequence;
                return sequence == (ushort)(first + 2) || sequence == (ushort)(first + 4);
            };
            for (int i = 0; i < 6; i++)
                offerer.SendRtp(video, new byte[200], (uint)(3000 * i), true, 96);
            offerer.DropOutgoing = null;
            await Until(() => sequences.Count == 4, "the packets not lost");
            CollectionAssert.DoesNotContain(sequences.ToArray(), (ushort)(first + 2));

            // a generic NACK for the third packet, and for the fifth through bit 1 of its bitmask (RFC 4585 6.2.1)
            byte[] nack = new byte[16];
            nack[0] = 0x80 | 1;
            nack[1] = (byte)PacketType.TransportFeedback;
            BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(2), 3);
            BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(4), 0x01020304);
            BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(8), video.LocalSsrc);
            BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(12), (ushort)(first + 2));
            BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(14), 0x0002);
            Assert.IsTrue(answerer.SendRtcp(RTCPUtilities.CreateCompoundPacket(RTCPUtilities.CreateReceiverReport(new ReceiverReport { SSRC = 0x01020304 }), nack)));

            await Until(() => sequences.Count == 6, "the two sent again");
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 6).Select(i => (ushort)(first + i)).ToArray(), sequences.ToArray());
        }

        [TestMethod]
        public async Task SaysGoodbyeAsItCloses()
        {
            var trace = new ConcurrentQueue<string>();
            var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var video = offerer.AddTrack("video", H264());
            var goodbyes = new ConcurrentQueue<uint>();
            answerer.RtcpPacketReceived += (s, e) =>
            {
                foreach (var (at, size) in RTCPUtilities.SplitCompoundPacket(e.Buffer.AsSpan(0, e.Count)))
                {
                    if (e.Buffer[at + 1] == PacketType.Goodbye)
                        goodbyes.Enqueue(BinaryPrimitives.ReadUInt32BigEndian(e.Buffer.AsSpan(at + 4)));
                }
            };

            await Connect(offerer, answerer, trace);
            offerer.SendRtp(video, new byte[100], 0, true, 96);
            offerer.Close();

            await Until(() => goodbyes.Contains(video.LocalSsrc), "the BYE of the video's source");
            await Until(() => answerer.State == PeerConnectionState.Closed, "the answerer to close, of the close_notify");
            Assert.IsFalse(offerer.SendRtp(video, new byte[100], 0, true, 96), "nothing sent once closed");
        }

        [TestMethod]
        public async Task KeepsTheTracksTheAnswerTakes()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = new PeerConnection(new PeerConnectionOptions
            {
                Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled),
                Trace = message => trace.Enqueue("answerer: " + message),
                // only video, and only H.264
                AcceptFormat = (kind, format) => kind == "video" && format.Name == "H264",
            });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 98, Name = "VP8", ClockRate = 90000 }, H264());
            var audio = offerer.AddTrack("audio", Opus());
            Assert.AreEqual(MediaDirection.SendOnly, video.Direction);
            Assert.IsNull(video.CurrentDirection, "of no answer yet");

            await Connect(offerer, answerer, trace);

            Assert.IsFalse(video.IsRejected);
            Assert.AreEqual(MediaDirection.SendOnly, video.CurrentDirection);
            Assert.AreEqual("H264", video.Formats.Single().Name, "the format the answer took");
            Assert.IsTrue(audio.IsRejected);
            Assert.AreEqual(MediaDirection.Inactive, audio.CurrentDirection);
            Assert.AreEqual(MediaDirection.RecvOnly, answerer.Tracks.Single().CurrentDirection);
            Assert.IsFalse(offerer.SendRtp(audio, new byte[10], 0, false, 111), "a rejected track sends nothing");
            Assert.IsFalse(offerer.SendRtp(video, new byte[10], 0, false, 98), "nor of a format not taken");
            Assert.IsTrue(offerer.SendRtp(video, new byte[10], 0, false, 96));
        }
    }
}
