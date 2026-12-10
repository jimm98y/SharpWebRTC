using SharpWebRTC.SDP;
using SharpSCTP.DataChannels;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>Data channels (RFC 8831) between two connections: with an offer of data alone, and with one that also has media.</summary>
    [TestClass]
    public class TestDataChannels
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
        });

        [TestMethod]
        public async Task OfDataAlone()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var received = new ConcurrentQueue<DataChannel>();
            answerer.DataChannelReceived += (s, e) => received.Enqueue(e.Channel);

            var chat = offerer.CreateDataChannel("chat");
            string offer = await offerer.CreateOfferAsync();
            StringAssert.Contains(offer, "m=application 9 UDP/DTLS/SCTP webrtc-datachannel");
            StringAssert.Contains(offer, "a=sctp-port:5000");
            string answer = await answerer.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "m=application 9 UDP/DTLS/SCTP webrtc-datachannel");
            StringAssert.Contains(answer, "a=group:BUNDLE 0");
            offerer.SetAnswer(answer);

            await Until(() => chat.State == DataChannelState.Open && received.Count == 1, "the channel to open\r\n" + string.Join("\r\n", trace));
            Assert.AreEqual(1, chat.Id % 2, "of the answerer active, the offerer the DTLS server: odd ids");
            Assert.IsTrue(received.TryPeek(out var remote));
            Assert.AreEqual("chat", remote.Label);

            var atAnswerer = new ConcurrentQueue<string>();
            var atOfferer = new ConcurrentQueue<string>();
            remote.MessageReceived += (s, e) => atAnswerer.Enqueue(e.Text);
            chat.MessageReceived += (s, e) => atOfferer.Enqueue(e.IsBinary ? e.Data.Length.ToString() : e.Text);
            chat.Send("hello");
            remote.Send(new byte[3000]);
            await Until(() => atAnswerer.Count == 1 && atOfferer.Count == 1, "the messages");
            Assert.AreEqual("hello", atAnswerer.Single());
            Assert.AreEqual("3000", atOfferer.Single(), "of more than one packet");
        }

        [TestMethod]
        public async Task OfAnOfferOfSctpmap()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            var received = new ConcurrentQueue<DataChannel>();
            answerer.DataChannelReceived += (s, e) => received.Enqueue(e.Channel);
            var chat = offerer.CreateDataChannel("chat");

            // in the form used by the drafts before RFC 8841
            string offer = (await offerer.CreateOfferAsync())
                .Replace("UDP/DTLS/SCTP webrtc-datachannel", "DTLS/SCTP 5000").Replace("a=sctp-port:5000", "a=sctpmap:5000 webrtc-datachannel 1024");
            string answer = await answerer.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "m=application 9 DTLS/SCTP 5000\r\n");
            StringAssert.Contains(answer, "a=sctpmap:5000 webrtc-datachannel 1024\r\n");
            Assert.IsFalse(answer.Contains("a=sctp-port"), "of the form of the offer");
            offerer.SetAnswer(answer);

            await Until(() => chat.State == DataChannelState.Open && received.Count == 1, "the channel to open\r\n" + string.Join("\r\n", trace));
        }

        [TestMethod]
        public async Task OfThePeersSctpPort()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            offerer.CreateDataChannel("chat");
            await answerer.CreateAnswerAsync((await offerer.CreateOfferAsync()).Replace("a=sctp-port:5000", "a=sctp-port:5001"));
            var sctp = (SharpSCTP.SctpAssociation)typeof(PeerConnection).GetField("_sctp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(answerer);
            Assert.AreEqual((ushort)5001, sctp.RemotePort);
        }

        [TestMethod]
        public async Task OfMediaAndDataAddedLater()
        {
            var trace = new ConcurrentQueue<string>();
            using var offerer = Create(SharpICE.IceRole.Controlling, trace, "offerer");
            using var answerer = Create(SharpICE.IceRole.Controlled, trace, "answerer");
            offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect\r\n" + string.Join("\r\n", trace));

            // the answerer, once connected, renegotiates with an offer of its own
            var received = new ConcurrentQueue<DataChannel>();
            offerer.DataChannelReceived += (s, e) => received.Enqueue(e.Channel);
            var needed = new TaskCompletionSource<bool>();
            answerer.NegotiationNeeded += (s, e) => needed.TrySetResult(true);
            var channel = answerer.CreateDataChannel("later");
            Assert.AreEqual(0, channel.Id % 2, "the answerer, active, the DTLS client: even ids");
            await Until(() => needed.Task.IsCompleted, "a negotiation needed");
            answerer.SetAnswer(await offerer.CreateAnswerAsync(await answerer.CreateOfferAsync()));
            Assert.AreEqual(2, answerer.LocalDescription.Media.Count);

            await Until(() => channel.State == DataChannelState.Open && received.Count == 1, "the channel to open\r\n" + string.Join("\r\n", trace));
            Assert.IsTrue(received.TryPeek(out var remote));
            Assert.AreEqual("later", remote.Label);
        }
    }
}
