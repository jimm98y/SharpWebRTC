using SharpRTP;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>Sends a packetizer's payloads on a track with a given payload type.</summary>
    internal sealed class TrackWriter : IRTPPayloadWriter
    {
        private readonly PeerConnection _connection;
        private readonly MediaTrack _track;
        private readonly int _payloadType;

        public TrackWriter(PeerConnection connection, MediaTrack track, int payloadType) => (_connection, _track, _payloadType) = (connection, track, payloadType);

        public int MaxPayload => 1100;

        public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker) => _connection.SendRtp(_track, payload, timestamp, marker, _payloadType);
    }

    /// <summary>Collects a copy of each frame a depacketizer produces, and counts the frames it dropped.</summary>
    internal sealed class FrameList : IRTPFrameSink
    {
        public readonly List<byte[]> Frames = new List<byte[]>();
        public int Lost;

        void IRTPFrameSink.Frame(byte[] buffer, int offset, int count, uint timestamp) => Frames.Add(buffer.AsSpan(offset, count).ToArray());

        void IRTPFrameSink.Lost() => Lost++;

        /// <summary>The frames that SharpRTP's depacketizer for a codec puts together from the payloads received.</summary>
        public static List<byte[]> Of(string codec, IEnumerable<(byte[] Payload, ushort Sequence, uint Timestamp, bool Marker)> packets)
        {
            var depacketizer = RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat(codec, 90000));
            var sink = new FrameList();
            foreach (var p in packets)
                depacketizer.Depacketize(p.Payload, p.Sequence, p.Timestamp, p.Marker, sink);
            return sink.Frames;
        }
    }

    /// <summary>
    /// Encoded frames sent with <see cref="PeerConnection.SendFrame(MediaTrack, ReadOnlySpan{byte}, uint, int)"/> and received
    /// through <see cref="PeerConnection.FrameReceived"/>: for each codec they arrive as they were sent, and a frame with a lost
    /// packet makes the receiver ask for a key frame.
    /// </summary>
    [TestClass]
    public class TestFrames
    {
        // no zero bytes, so no start code inside
        private static byte[] Filler(int length, int seed)
        {
            var data = new byte[length];
            new Random(seed).NextBytes(data);
            for (int i = 0; i < data.Length; i++)
                if (data[i] == 0)
                    data[i] = 1;
            return data;
        }

        private static byte[] AnnexB(params byte[][] nals) => nals.SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(n)).ToArray();

        private static byte[] Prefixed(byte[] prefix, byte[] data) => prefix.Concat(data).ToArray();

        // frames for each codec as an encoder makes them: a key frame larger than a packet, then a small frame
        private static byte[][] Frames(string codec) => codec switch
        {
            "H264" => new[]
            {
                AnnexB(Prefixed(new byte[] { 0x67 }, Filler(12, 1)), Prefixed(new byte[] { 0x68 }, Filler(4, 2)), Prefixed(new byte[] { 0x65 }, Filler(5000, 3))),
                AnnexB(Prefixed(new byte[] { 0x41 }, Filler(300, 4))),
            },
            "H265" => new[]
            {
                AnnexB(Prefixed(new byte[] { 32 << 1, 1 }, Filler(24, 1)), Prefixed(new byte[] { 33 << 1, 1 }, Filler(40, 2)), Prefixed(new byte[] { 34 << 1, 1 }, Filler(8, 3)), Prefixed(new byte[] { 19 << 1, 1 }, Filler(5000, 4))),
                AnnexB(Prefixed(new byte[] { 1 << 1, 1 }, Filler(300, 5))),
            },
            // a temporal delimiter, a sequence header and a frame, each with its size field
            "AV1" => new[]
            {
                new byte[] { 0x12, 0x00, 0x0A, 12 }.Concat(Filler(12, 1)).Concat(new byte[] { 0x32, 0x88, 0x27 }).Concat(Filler(5000, 2)).ToArray(),
                new byte[] { 0x12, 0x00, 0x32, 0xAC, 0x02 }.Concat(Filler(300, 3)).ToArray(),
            },
            // for VP9, a key frame's uncompressed header (VP9 6.2: profile 0, the sync code, BT.601, 640 by 480), then an
            //  inter frame; for VP8, a key frame's tag and start code, then an inter frame. Frames before a key frame are dropped
            "VP9" => new[]
            {
                Prefixed(new byte[] { 0x82, 0x49, 0x83, 0x42, 0x20, 0x27, 0xF0, 0x1D, 0xF0 }, Filler(5000, 1)),
                Prefixed(new byte[] { 0x86 }, Filler(300, 2)),
            },
            "VP8" => new[]
            {
                Prefixed(new byte[] { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A }, Filler(5000, 1)),
                Prefixed(new byte[] { 0x31 }, Filler(300, 2)),
            },
            _ => new[] { Filler(5000, 1), Filler(300, 2) },
        };

        private static async Task<(PeerConnection Sender, PeerConnection Receiver, MediaTrack Track)> Connect(string kind, RtpFormat format, Action<PeerConnectionOptions> configure = null)
        {
            var senderOptions = new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) };
            var receiverOptions = new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) };
            configure?.Invoke(senderOptions);
            configure?.Invoke(receiverOptions);
            var sender = new PeerConnection(senderOptions);
            var receiver = new PeerConnection(receiverOptions);
            var track = sender.AddTrack(kind, format);
            sender.SetAnswer(await receiver.CreateAnswerAsync(await sender.CreateOfferAsync()));
            await TestPeers.Until(() => sender.State == PeerConnectionState.Connected && receiver.State == PeerConnectionState.Connected, "both to connect");
            return (sender, receiver, track);
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        public async Task FramesArriveAsTheyWereSent(string codec)
        {
            var (sender, receiver, track) = await Connect("video", new RtpFormat { PayloadType = 96, Name = codec, ClockRate = 90000 });
            using (sender)
            using (receiver)
            {
                var received = new ConcurrentQueue<(byte[] Frame, uint Timestamp, string Codec)>();
                receiver.FrameReceived += (s, e) => received.Enqueue((e.Buffer.AsSpan(e.Offset, e.Count).ToArray(), e.Timestamp, e.Format.Name));
                var frames = Frames(codec);
                for (int i = 0; i < frames.Length; i++)
                    Assert.IsTrue(sender.SendFrame(track, frames[i], (uint)(3000 * (i + 1)), 96));
                await TestPeers.Until(() => received.Count == frames.Length, "each frame");
                var got = received.ToArray();
                for (int i = 0; i < frames.Length; i++)
                {
                    CollectionAssert.AreEqual(frames[i], got[i].Frame, $"frame {i}");
                    Assert.AreEqual((uint)(3000 * (i + 1)), got[i].Timestamp);
                    Assert.AreEqual(codec, got[i].Codec);
                }
            }
        }

        [TestMethod]
        public async Task FramesOfOpusArriveAPacketEach()
        {
            var (sender, receiver, track) = await Connect("audio", new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 });
            using (sender)
            using (receiver)
            {
                var received = new ConcurrentQueue<byte[]>();
                receiver.FrameReceived += (s, e) => received.Enqueue(e.Buffer.AsSpan(e.Offset, e.Count).ToArray());
                var frames = Enumerable.Range(0, 5).Select(i => Filler(80 + i, i)).ToArray();
                for (int i = 0; i < frames.Length; i++)
                    Assert.IsTrue(sender.SendFrame(track, frames[i], (uint)(960 * i), 111));
                await TestPeers.Until(() => received.Count == frames.Length, "each frame");
                CollectionAssert.AreEqual(frames.SelectMany(f => f).ToArray(), received.SelectMany(f => f).ToArray());
            }
        }

        [TestMethod]
        public async Task AFrameOfAPacketLostAsksForAKeyFrame()
        {
            var (sender, receiver, track) = await Connect("video", new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000, Parameters = "packetization-mode=1" });
            using (sender)
            using (receiver)
            {
                int requested = 0;
                sender.KeyFrameRequested += (s, t) => Interlocked.Increment(ref requested);
                var received = new ConcurrentQueue<uint>();
                receiver.FrameReceived += (s, e) => received.Enqueue(e.Timestamp);
                // on the media SSRC, a packet of the second frame is lost for good: its retransmissions are lost as well
                uint media = track.LocalSsrc;
                int index = 0;
                ushort lost = 0;
                bool lostSet = false;
                receiver.DropIncoming = (ssrc, sequence) =>
                {
                    if (ssrc != media)
                        return true;
                    if (!lostSet && Interlocked.Increment(ref index) == 9)
                        (lost, lostSet) = (sequence, true);
                    return lostSet && sequence == lost;
                };
                var key = Frames("H264")[0];
                for (int i = 0; i < 4; i++)
                    Assert.IsTrue(sender.SendFrame(track, key, (uint)(3000 * (i + 1)), 96));
                await TestPeers.Until(() => received.Count == 3 && requested > 0, "the three frames whole, and a key frame asked for of the one lost");
                CollectionAssert.AreEqual(new uint[] { 3000, 9000, 12000 }, received.ToArray());
            }
        }

        // a payload format of the tests' own: each packet starts with a byte that is 1 on a frame's first packet; the last is marked
        private sealed class ChunkPacketizer : IRTPPacketizer
        {
            public int Frames;

            public bool IsKeyFrame(ReadOnlySpan<byte> frame) => true;

            public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
            {
                Frames++;
                var packet = new byte[writer.MaxPayload];
                bool sent = true;
                for (int offset = 0; offset < frame.Length;)
                {
                    int size = Math.Min(writer.MaxPayload - 1, frame.Length - offset);
                    packet[0] = (byte)(offset == 0 ? 1 : 0);
                    frame.Slice(offset, size).CopyTo(packet.AsSpan(1));
                    offset += size;
                    sent &= writer.Write(packet.AsSpan(0, 1 + size), timestamp, offset == frame.Length);
                }
                return sent;
            }
        }

        private sealed class ChunkDepacketizer : IRTPDepacketizer
        {
            private readonly List<byte> _frame = new List<byte>();
            private bool _started;
            public int Packets;

            public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
            {
                Packets++;
                if (payload[0] == 1)
                {
                    _frame.Clear();
                    _started = true;
                }
                if (!_started)
                    return;
                _frame.AddRange(payload.Slice(1).ToArray());
                if (marker)
                {
                    _started = false;
                    var frame = _frame.ToArray();
                    sink.Frame(frame, 0, frame.Length, timestamp);
                }
            }
        }

        [TestMethod]
        public async Task ACodecIsAddedOfAPacketizerFromOutside()
        {
            var packetizer = new ChunkPacketizer();
            var depacketizers = new ConcurrentBag<ChunkDepacketizer>();
            // a codec whose name SharpWebRTC doesn't know: the answer accepts it because a depacketizer is registered for it
            var (sender, receiver, track) = await Connect("video", new RtpFormat { PayloadType = 96, Name = "X-CHUNK", ClockRate = 90000 }, options =>
            {
                options.Packetizers["X-CHUNK"] = format => packetizer;
                options.Depacketizers["x-chunk"] = format =>
                {
                    var depacketizer = new ChunkDepacketizer();
                    depacketizers.Add(depacketizer);
                    return depacketizer;
                };
            });
            using (sender)
            using (receiver)
            {
                var received = new ConcurrentQueue<(byte[] Frame, uint Timestamp)>();
                receiver.FrameReceived += (s, e) => received.Enqueue((e.Buffer.AsSpan(e.Offset, e.Count).ToArray(), e.Timestamp));
                var frames = new[] { Filler(3000, 1), Filler(200, 2) };
                Assert.IsTrue(sender.SendFrame(track, frames[0], 3000, 96));
                Assert.IsTrue(sender.SendFrame(track, frames[1], 6000, 96));
                await TestPeers.Until(() => received.Count == 2, "both frames");
                var got = received.ToArray();
                CollectionAssert.AreEqual(frames[0], got[0].Frame);
                CollectionAssert.AreEqual(frames[1], got[1].Frame);
                CollectionAssert.AreEqual(new uint[] { 3000, 6000 }, got.Select(g => g.Timestamp).ToArray());
                Assert.AreEqual(2, packetizer.Frames);
                Assert.AreEqual(1, depacketizers.Count, "one a source");
                Assert.AreEqual(4, depacketizers.Single().Packets);
            }
        }

        [TestMethod]
        public async Task TheAnswerTakesACodecOfADepacketizerAlone()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "X-CHUNK", ClockRate = 90000 }, new RtpFormat { PayloadType = 102, Name = "H264", ClockRate = 90000, Parameters = "packetization-mode=1" });
            string offer = await offerer.CreateOfferAsync();

            using var plain = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            string answer = await plain.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, "a=rtpmap:102 H264/90000");
            Assert.DoesNotContain("X-CHUNK", answer, "of no depacketizer of it");

            var options = new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) };
            options.Depacketizers["X-CHUNK"] = format => new ChunkDepacketizer();
            using var extended = new PeerConnection(options);
            StringAssert.Contains(await extended.CreateAnswerAsync(offer), "a=rtpmap:96 X-CHUNK/90000", "of its depacketizer");
        }

        [TestMethod]
        public async Task ABuiltInCodecIsReplacedFromOutside()
        {
            var packetizer = new ChunkPacketizer();
            var depacketizer = new ChunkDepacketizer();
            var (sender, receiver, track) = await Connect("video", new RtpFormat { PayloadType = 96, Name = "H264", ClockRate = 90000 }, options =>
            {
                options.Packetizers["H264"] = format => packetizer;
                options.Depacketizers["H264"] = format => depacketizer;
            });
            using (sender)
            using (receiver)
            {
                var received = new ConcurrentQueue<byte[]>();
                receiver.FrameReceived += (s, e) => received.Enqueue(e.Buffer.AsSpan(e.Offset, e.Count).ToArray());
                // no start code: the built-in H.264 format would not deliver the frame as it was sent
                var frame = Filler(2500, 3);
                Assert.IsTrue(sender.SendFrame(track, frame, 3000, 96));
                await TestPeers.Until(() => received.Count == 1, "the frame");
                CollectionAssert.AreEqual(frame, received.Single());
                Assert.AreEqual(1, packetizer.Frames);
                Assert.AreEqual(3, depacketizer.Packets);
            }
        }

        [TestMethod]
        public async Task ABuiltInCodecIsRemovedFromOutside()
        {
            var (sender, receiver, track) = await Connect("audio", new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 }, options => options.Packetizers.Remove("OPUS"));
            using (sender)
            using (receiver)
                Assert.ThrowsExactly<NotSupportedException>(() => sender.SendFrame(track, new byte[] { 1, 2, 3 }, 0, 111));
        }

#if NET
        private static RtpFormat FormatOf(string codec) => codec == "opus"
            ? new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 }
            : new RtpFormat { PayloadType = 96, Name = codec, ClockRate = 90000 };

        private static byte[][] FramesOf(string codec) => codec == "opus" ? new[] { Filler(120, 1), Filler(90, 2) } : Frames(codec);

        // runs on its own thread after a warm-up, as TestCongestionControl.NoAllocationOfSendingPaced does: at least one of up
        // to 5 rounds must allocate nothing; an allocation for each frame, or every few frames, would show up in every round
        private static List<long> Rounds(Action<int> work)
        {
            var rounds = new List<long>();
            var thread = new Thread(() =>
            {
                work(200);
                for (int round = 0; round < 5 && (rounds.Count == 0 || rounds[rounds.Count - 1] != 0); round++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    work(300);
                    rounds.Add(GC.GetAllocatedBytesForCurrentThread() - before);
                }
            });
            thread.Start();
            thread.Join();
            return rounds;
        }

        // runs alone, as TestCongestionControl.NoAllocationOfSendingPaced does: with the other tests' pacer threads draining
        // too, the queue's depth (and so what the array pool holds) depends on their timing
        [TestMethod, DoNotParallelize]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        [DataRow("opus")]
        public async Task NoAllocationOfFramesSent(string codec)
        {
            var format = FormatOf(codec);
            var (sender, receiver, track) = await Connect(codec == "opus" ? "audio" : "video", format);
            using (sender)
            using (receiver)
            {
                var frames = FramesOf(codec);
                uint timestamp = 0;
                var rounds = Rounds(count =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        timestamp += 3000;
                        sender.SendFrame(track, frames[i % frames.Length], timestamp, format.PayloadType);
                        Thread.Sleep(1);
                    }
                });
                Assert.AreEqual(0, rounds[rounds.Count - 1], $"bytes of each 300 frames: {string.Join(", ", rounds)}");
            }
        }

        // collects a packetizer's output as RTP packets with their own header; the sequence numbers and timestamps are
        // written later, as the packets are delivered
        private sealed class PacketWriter : IRTPPayloadWriter
        {
            private readonly int _payloadType;
            public readonly List<(byte[] Packet, int Frame)> Packets = new List<(byte[], int)>();
            public int Frame;

            public PacketWriter(int payloadType) => _payloadType = payloadType;

            public int MaxPayload => 1100;

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                var packet = new byte[12 + payload.Length];
                packet[0] = 0x80;
                packet[1] = (byte)((marker ? 0x80 : 0) | _payloadType);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 0x12345678);
                payload.CopyTo(packet.AsSpan(12));
                Packets.Add((packet, Frame));
                return true;
            }
        }

        [TestMethod]
        [DataRow("H264")]
        [DataRow("H265")]
        [DataRow("AV1")]
        [DataRow("VP9")]
        [DataRow("VP8")]
        [DataRow("opus")]
        public void NoAllocationOfFramesReceived(string codec)
        {
            var format = FormatOf(codec);
            using var connection = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var track = connection.AddTrack(codec == "opus" ? "audio" : "video", format);
            var frames = FramesOf(codec);
            var writer = new PacketWriter(format.PayloadType);
            var packetizer = new PeerConnectionOptions().Packetizers[codec](format);
            for (int i = 0; i < frames.Length; i++, writer.Frame++)
                packetizer.Packetize(frames[i], 0, writer);
            var packets = writer.Packets.ToArray();
            int received = 0;
            connection.FrameReceived += (s, e) => received++;

            ushort sequence = 0;
            uint timestamp = 0;
            var rounds = Rounds(count =>
            {
                for (int i = 0; i < count; i++)
                {
                    timestamp += 3000;
                    foreach (var (packet, frame) in packets)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence++);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp + (uint)frame);
                        connection.Deliver(track, packet, packet.Length, DateTime.UtcNow);
                    }
                }
            });
            Assert.AreEqual(0, rounds[rounds.Count - 1], $"bytes of each 300 rounds of {frames.Length} frames: {string.Join(", ", rounds)}");
            Assert.AreEqual((200 + 300 * rounds.Count) * frames.Length, received, "each frame whole");
        }
#endif

        [TestMethod]
        public async Task FramesOfACodecOfNoPacketizerAreNotSent()
        {
            var (sender, receiver, track) = await Connect("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 }, options => options.Packetizers.Remove("VP8"));
            using (sender)
            using (receiver)
            {
                Assert.ThrowsExactly<NotSupportedException>(() => sender.SendFrame(track, new byte[] { 1, 2, 3 }, 3000, 96));
                Assert.IsFalse(sender.SendFrame(track, new byte[] { 1, 2, 3 }, 3000, 97), "of a payload type not of the track");
            }
        }
    }
}
