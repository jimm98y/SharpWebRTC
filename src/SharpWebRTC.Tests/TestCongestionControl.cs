using SharpWebRTC.SDP;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// Congestion control: transport-wide feedback written of the arrivals and read back, the estimate of a clear path, of a
    /// path that builds a queue and of one that loses, the pace of the packets of video, and all of it of two connections.
    /// </summary>
    [TestClass]
    public class TestCongestionControl
    {
        private sealed class Collector : IFeedbackReceiver
        {
            public readonly List<(ushort Sequence, long? Arrival)> Packets = new List<(ushort, long?)>();
            public void BeginFeedback() { }
            public void Received(ushort sequence, long arrival) => Packets.Add((sequence, arrival));
            public void Lost(ushort sequence) => Packets.Add((sequence, null));
            public void EndFeedback() { }
        }

        [TestMethod]
        public void FeedbackOfTheArrivalsReadBack()
        {
            var arrivals = new TransportFeedback();
            long time = 10_000_000_000;
            var expected = new List<(ushort, long?)>();
            // across the wrap of the sequence numbers, of each tenth lost, and of a pause of 100 ms - a delta of 2 bytes
            for (int i = 0; i < 300; i++)
            {
                ushort sequence = unchecked((ushort)(65400 + i));
                time += i == 150 ? 100_000 : 1_000;
                if (i % 10 == 3)
                {
                    expected.Add((sequence, null));
                    continue;
                }
                arrivals.Record(sequence, 1234, time);
                expected.Add((sequence, time));
            }
            var packet = new byte[TransportFeedback.MaxLength];
            int length = arrivals.Write(packet, 42);
            Assert.IsTrue(length > 0 && length % 4 == 0);
            Assert.AreEqual(0, arrivals.Write(packet, 42), "nothing more to tell of");

            var collector = new Collector();
            Assert.IsTrue(TransportFeedback.Read(packet.AsSpan(0, length), collector));
            Assert.AreEqual(expected.Count, collector.Packets.Count);
            long? first = null, firstExpected = null;
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.AreEqual(expected[i].Item1, collector.Packets[i].Sequence);
                Assert.AreEqual(expected[i].Item2.HasValue, collector.Packets[i].Arrival.HasValue, $"of {i}");
                if (!expected[i].Item2.HasValue)
                    continue;
                first ??= collector.Packets[i].Arrival;
                firstExpected ??= expected[i].Item2;
                // of the peer's clock, of units of 250 us: each as far from the first as it was
                long apart = collector.Packets[i].Arrival.Value - first.Value;
                long expectedApart = expected[i].Item2.Value - firstExpected.Value;
                Assert.IsTrue(Math.Abs(apart - expectedApart) < 500, $"of {i}: {apart} against {expectedApart}");
            }
        }

        [TestMethod]
        public void FeedbackOfARunRead()
        {
            // as Chrome writes them: a run of 5 received of small deltas, then a run of 3 lost
            byte[] packet =
            {
                0x8F, 205, 0, 7, 0, 0, 0, 1, 0, 0, 0, 2,
                0x00, 0x10, 0x00, 0x08, 0x00, 0x00, 0x01, 0x00,
                0x20, 0x05, 0x00, 0x03,
                4, 4, 4, 4, 4, 0, 0, 0,
            };
            var collector = new Collector();
            Assert.IsTrue(TransportFeedback.Read(packet, collector));
            Assert.AreEqual(8, collector.Packets.Count);
            Assert.IsTrue(collector.Packets.Take(5).All(p => p.Arrival.HasValue));
            Assert.IsTrue(collector.Packets.Skip(5).All(p => !p.Arrival.HasValue));
            Assert.AreEqual(1000, collector.Packets[1].Arrival - collector.Packets[0].Arrival, "of 4 units of 250 us");
            Assert.AreEqual((ushort)23, collector.Packets[7].Sequence);
        }

        // the estimate of a path, of packets of 1000 bytes sent of a rate, each arriving as the path lets it: of its capacity
        // and delay, and of each one in so many lost; told of each 50 ms
        private static long Simulate(long start, double sendBitsPerSecond, double capacityBitsPerSecond, int lostOfEach, double seconds)
        {
            var estimator = new BandwidthEstimator(start, 30_000, 10_000_000);
            var arrivals = new TransportFeedback();
            var packet = new byte[TransportFeedback.MaxLength];
            long interval = (long)(8_000_000_000.0 / sendBitsPerSecond);
            long transmission = (long)(8_000_000_000.0 / capacityBitsPerSecond);
            long sent = 1_000_000, pathFree = 0, nextFeedback = sent + 50_000;
            ushort sequence = 0;
            while (sent < 1_000_000 + seconds * 1_000_000)
            {
                estimator.Sent(sequence, 1000, sent);
                long arrival = Math.Max(sent, pathFree) + transmission;
                pathFree = arrival;
                if (lostOfEach == 0 || sequence % lostOfEach != 0)
                    arrivals.Record(sequence, 1, arrival + 20_000);
                sequence++;
                sent += interval;
                if (sent >= nextFeedback)
                {
                    int length;
                    while ((length = arrivals.Write(packet, 2)) > 0)
                        estimator.OnFeedback(packet.AsSpan(0, length), nextFeedback);
                    nextFeedback += 50_000;
                }
            }
            return estimator.Estimate;
        }

        // a path of a capacity, its packets of 1000 bytes sent of a rate for so long, told of each 50 ms: of an estimator kept
        // from one rate to the next, as of a probe
        private sealed class SimulatedPath
        {
            public readonly BandwidthEstimator Estimator = new BandwidthEstimator(600_000, 30_000, 10_000_000);
            private readonly TransportFeedback _arrivals = new TransportFeedback();
            private readonly byte[] _packet = new byte[TransportFeedback.MaxLength];
            private readonly double _capacity;
            public long Now = 1_000_000;
            // of each so many packets one lost; of 0, none
            public int LostOfEach;
            // the peer's clock, of microseconds, against this side's: its arrivals told of of it
            private readonly long _peerClock;
            private long _pathFree, _nextFeedback = 1_050_000;
            private ushort _sequence;

            public SimulatedPath(double capacityBitsPerSecond, long peerClock = 0)
            {
                _capacity = capacityBitsPerSecond;
                _peerClock = peerClock;
            }

            public void Send(double bitsPerSecond, double seconds)
            {
                long interval = (long)(8_000_000_000.0 / bitsPerSecond), transmission = (long)(8_000_000_000.0 / _capacity);
                long end = Now + (long)(seconds * 1_000_000);
                while (Now < end)
                {
                    Estimator.Sent(_sequence, 1000, Now);
                    long arrival = Math.Max(Now, _pathFree) + transmission;
                    _pathFree = arrival;
                    if (LostOfEach == 0 || _sequence % LostOfEach != 0)
                        _arrivals.Record(_sequence, 1, arrival + 20_000 + _peerClock);
                    _sequence++;
                    Now += interval;
                    while (Now >= _nextFeedback)
                    {
                        int length;
                        while ((length = _arrivals.Write(_packet, 2)) > 0)
                            Estimator.OnFeedback(_packet.AsSpan(0, length), _nextFeedback);
                        _nextFeedback += 50_000;
                    }
                }
            }
        }

        [TestMethod]
        public void AProbeOfAClearPathRaisesTheEstimateAndItIsKept()
        {
            // of a camera's 500 kb/s: of growth alone, held to half again of it
            var path = new SimulatedPath(100_000_000);
            path.Send(500_000, 10);
            Assert.IsTrue(path.Estimator.Estimate < 1_000_000, $"{path.Estimator.Estimate}");
            // topped up to 4 Mb/s for a second: the estimate of it at once, and kept of the 500 kb/s after
            path.Estimator.BeginProbe(path.Now);
            path.Send(4_000_000, 1);
            path.Estimator.ProbeSent(path.Now);
            path.Send(500_000, 0.3);
            long rate = path.Estimator.EndProbe(4_000_000);
            Assert.IsTrue(rate > 3_500_000, $"{rate}");
            Assert.IsTrue(path.Estimator.Estimate > 3_500_000, $"{path.Estimator.Estimate}");
            path.Send(500_000, 10);
            Assert.IsTrue(path.Estimator.Estimate > 3_500_000, $"{path.Estimator.Estimate} after 10 s of 500 kb/s");
        }

        [TestMethod]
        public void OfLossesTheEstimateIsNotGrownBackOfASenderOfLess()
        {
            // probed to 4 Mb/s, then of a third of 4 Mb/s lost: cut; then of 500 kb/s of no loss - a stream switched down to -
            //  no more than half again of it, not back to 4 of 5% each 300 ms
            var path = new SimulatedPath(100_000_000);
            path.Send(500_000, 5);
            path.Estimator.BeginProbe(path.Now);
            path.Send(4_000_000, 1);
            path.Estimator.ProbeSent(path.Now);
            path.Send(500_000, 0.3);
            path.Estimator.EndProbe(4_000_000);
            path.LostOfEach = 3;
            path.Send(4_000_000, 2);
            long cut = path.Estimator.Estimate;
            Assert.IsTrue(cut < 3_000_000, $"{cut} of the losses");
            path.LostOfEach = 0;
            path.Send(500_000, 10);
            Assert.IsTrue(path.Estimator.Estimate < 1_500_000, $"{path.Estimator.Estimate} after 10 s of 500 kb/s, of {cut} after the losses");
        }

        [TestMethod]
        public void AProbeOfANarrowPathRaisesNothing()
        {
            // of a path of 1.5 Mb/s, a probe of 4 builds a queue: nothing of it taken
            var path = new SimulatedPath(1_500_000);
            path.Send(500_000, 10);
            long before = path.Estimator.Estimate;
            path.Estimator.BeginProbe(path.Now);
            path.Send(4_000_000, 1);
            path.Estimator.ProbeSent(path.Now);
            path.Send(500_000, 0.3);
            Assert.AreEqual(0, path.Estimator.EndProbe(4_000_000));
            Assert.IsTrue(path.Estimator.Estimate <= Math.Max(before, 1_500_000), $"{path.Estimator.Estimate}");
        }

        // the peer's clock of feedback is of 24 bits of 64 ms: of 2^23 of them, 6.2 days, and wrapped of 2^24, 12.4
        [TestMethod]
        [DataRow(0L, DisplayName = "of a clock just begun")]
        [DataRow(536_870_912_000L + 1_000_000, DisplayName = "of a clock past 6.2 days")]
        [DataRow(1_073_741_824_000L - 11_500_000, DisplayName = "of a clock wrapped of the probe")]
        [DataRow(1_073_741_824_000L - 3_000_000, DisplayName = "of a clock wrapped before it")]
        public void OfAnyClockOfThePeerItsFeedbackIsRead(long peerClock)
        {
            // a clear path: the probe taken
            var clear = new SimulatedPath(100_000_000, peerClock);
            clear.Send(500_000, 10);
            clear.Estimator.BeginProbe(clear.Now);
            clear.Send(4_000_000, 1);
            clear.Estimator.ProbeSent(clear.Now);
            clear.Send(500_000, 0.3);
            long rate = clear.Estimator.EndProbe(4_000_000);
            Assert.IsTrue(rate > 3_500_000, $"{rate}");

            // a narrow one, sent more than it takes: of the queue building, the estimate below it
            var narrow = new SimulatedPath(1_500_000, peerClock);
            narrow.Send(1_000_000, 10);
            narrow.Send(3_000_000, 3);
            Assert.IsTrue(narrow.Estimator.Estimate < 1_500_000, $"{narrow.Estimator.Estimate}");
        }

        [TestMethod]
        public async Task ProbesOfCopiesOfItsVideo()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling), PaceAtSourceRate = true });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            // of some 450 kb/s, a frame of 5 packets each 100 ms, while it probes for 3 Mb/s
            using var stop = new CancellationTokenSource();
            var sending = Task.Run(async () =>
            {
                var payload = new byte[1100];
                for (uint frame = 0; !stop.IsCancellationRequested; frame++)
                {
                    for (int i = 0; i < 5; i++)
                        offerer.SendRtp(video, payload, frame * 9000, i == 4, 96);
                    await Task.Delay(100);
                }
            });
            await Task.Delay(500);
            long rate = await offerer.ProbeAsync(3_000_000, TimeSpan.FromSeconds(1));
            stop.Cancel();
            await sending;
            Assert.IsTrue(offerer._probesSent > 100, $"{offerer._probesSent} probes");
            Assert.IsTrue(rate > 2_000_000, $"{rate}");
            Assert.IsTrue(offerer.EstimatedBitrate > 2_000_000, $"{offerer.EstimatedBitrate}");
        }

        [TestMethod]
        public async Task OfNoTransportFeedbackNoneNegotiated()
        {
            // of either side not of it: neither the feedback nor the extension, and no packet of it
            foreach (var (offers, answers) in new[] { (false, true), (true, false) })
            {
                using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling), TransportFeedback = offers });
                using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled), TransportFeedback = answers });
                var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
                string offer = await offerer.CreateOfferAsync();
                Assert.AreEqual(offers, offer.Contains("transport-cc"), offer);
                Assert.AreEqual(offers, offer.Contains("transport-wide-cc"), offer);
                string answer = await answerer.CreateAnswerAsync(offer);
                Assert.IsFalse(answer.Contains("transport-cc"), answer);
                Assert.IsFalse(answer.Contains("transport-wide-cc"), answer);
                offerer.SetAnswer(answer);
                await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

                int feedbacks = 0;
                // of each packet of the compound one, of an empty receiver report first
                offerer.RtcpPacketReceived += (s, e) =>
                {
                    for (int at = e.Offset; at + 4 <= e.Offset + e.Count; at += 4 + 4 * System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(e.Buffer.AsSpan(at + 2)))
                    {
                        if (e.Buffer[at + 1] == 205 && (e.Buffer[at] & 0x1F) == 15)
                            Interlocked.Increment(ref feedbacks);
                    }
                };
                var payload = new byte[1100];
                for (uint frame = 0; frame < 10; frame++)
                {
                    offerer.SendRtp(video, payload, frame * 9000, true, 96);
                    await Task.Delay(50);
                }
                await Task.Delay(300);
                Assert.AreEqual(0, feedbacks, "transport-wide feedback");
                Assert.AreEqual(0, await offerer.ProbeAsync(3_000_000, TimeSpan.FromMilliseconds(300)), "a probe of no feedback");
            }
        }

        [TestMethod]
        public void TheEstimateGrowsOfAClearPath()
        {
            long estimate = Simulate(600_000, 4_000_000, 100_000_000, 0, 10);
            Assert.IsTrue(estimate > 900_000, $"{estimate}");
        }

        [TestMethod]
        public void TheEstimateFallsOfAQueue()
        {
            // of 4 Mb/s sent on a path of 1: its queue grows
            long estimate = Simulate(3_000_000, 4_000_000, 1_000_000, 0, 10);
            Assert.IsTrue(estimate < 1_500_000, $"{estimate}");
        }

        [TestMethod]
        public void TheEstimateFallsOfLoss()
        {
            long estimate = Simulate(3_000_000, 4_000_000, 100_000_000, 5, 5);
            Assert.IsTrue(estimate < 2_000_000, $"{estimate}");
        }

        [TestMethod]
        public void PacesOfItsRate()
        {
            int sent = 0;
            var done = new ManualResetEventSlim();
            using var pacer = new Pacer((buffer, length) => true, (sequence, length) => { if (Interlocked.Increment(ref sent) == 200) done.Set(); }, 4_000_000);
            var stopwatch = Stopwatch.StartNew();
            // of 1 Mb at 4 Mb/s: a quarter of a second, less the burst its budget allows
            for (int i = 0; i < 200; i++)
                pacer.Send(ArrayPool<byte>.Shared.Rent(625), 625, i);
            Assert.IsTrue(done.Wait(5000));
            Assert.IsTrue(stopwatch.ElapsedMilliseconds >= 180 && stopwatch.ElapsedMilliseconds < 1000, $"{stopwatch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void OfASourceOfItsOwnRateNoSlowerThanItComes()
        {
            // of an estimate of 50 kb/s and video of 1 Mb/s: of the floor, a queue of a few packets; of none, of dozens. Each
            //  packet of its time of a clock, not of a sleep after each: of the timer's 15.6 ms of Windows (of no process asking
            //  it finer) a sleep of 10 ms is of 16, the video of 625 kb/s, and the queue of none of some 23 packets
            int Queued(double sourceFactor)
            {
                using var pacer = new Pacer((buffer, length) => true, (sequence, length) => { }, 50_000, sourceFactor);
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++)
                {
                    while (clock.ElapsedMilliseconds < i * 10)
                        Thread.Sleep(1);
                    pacer.Send(pacer.Rent(1250), 1250, i);
                }
                return pacer.Queued;
            }
            int floored = Queued(2.5), estimated = Queued(0);
            Assert.IsTrue(floored < 20, $"{floored}");
            Assert.IsTrue(estimated > 30, $"{estimated}");
        }

        [TestMethod]
        public void KeepsAKeyFramesBuffersSpare()
        {
            using var pacer = new Pacer((buffer, length) => true, (sequence, length) => { }, 4_000_000);
            var buffers = Enumerable.Range(0, 100).Select(_ => pacer.Rent(1200)).ToArray();
            foreach (var buffer in buffers)
                pacer.Return(buffer);
            var again = Enumerable.Range(0, 100).Select(_ => pacer.Rent(1200)).ToArray();
            CollectionAssert.AreEquivalent(buffers, again);
        }

        [TestMethod]
        public async Task ConnectionsOfOneCertificate()
        {
            // of one certificate, two connections at once: each connects, of its fingerprint
            var certificate = PeerConnectionCertificate.Generate();
            var options = new Func<SharpICE.IceRole, PeerConnectionOptions>(role => new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(role), Certificate = certificate });
            using var a1 = new PeerConnection(options(SharpICE.IceRole.Controlling));
            using var a2 = new PeerConnection(options(SharpICE.IceRole.Controlling));
            using var b1 = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            using var b2 = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            Assert.AreEqual(certificate.Fingerprint, a1.LocalFingerprint);
            Assert.AreEqual(certificate.Fingerprint, a2.LocalFingerprint);
            Assert.AreNotEqual(a1.LocalFingerprint, b1.LocalFingerprint, "of no certificate given, its own");
            foreach (var (a, b) in new[] { (a1, b1), (a2, b2) })
            {
                a.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
                a.SetAnswer(await b.CreateAnswerAsync(await a.CreateOfferAsync()));
            }
            await TestPeers.Until(() => a1.State == PeerConnectionState.Connected && a2.State == PeerConnectionState.Connected
                && b1.State == PeerConnectionState.Connected && b2.State == PeerConnectionState.Connected, "all four to connect");
        }

        [TestMethod]
        public void SendsALongQueueInTwoSeconds()
        {
            // of 4 Mb at 100 kb/s, 40 s of the rate: sent faster, in the 2 s of a queue at most
            int sent = 0;
            var done = new ManualResetEventSlim();
            using var pacer = new Pacer((buffer, length) => true, (sequence, length) => { if (Interlocked.Increment(ref sent) == 500) done.Set(); }, 100_000);
            var stopwatch = Stopwatch.StartNew();
            for (int i = 0; i < 500; i++)
                pacer.Send(ArrayPool<byte>.Shared.Rent(1000), 1000, i);
            Assert.IsTrue(done.Wait(5000), $"{sent} sent");
            Assert.IsTrue(stopwatch.ElapsedMilliseconds < 3000, $"{stopwatch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void SendsTheAudioBeforeTheVideoQueued()
        {
            var order = new ConcurrentQueue<int>();
            var done = new ManualResetEventSlim();
            // of 100 kb/s: the video queued for seconds, the audio sent of the thread at once, in its order
            using var pacer = new Pacer((buffer, length) => true, (sequence, length) => { order.Enqueue(sequence); if (sequence == 1002) done.Set(); }, 100_000);
            for (int i = 0; i < 20; i++)
                pacer.Send(ArrayPool<byte>.Shared.Rent(1000), 1000, i);
            for (int i = 1000; i < 1003; i++)
                pacer.SendFirst(ArrayPool<byte>.Shared.Rent(100), 100, i);
            Assert.IsTrue(done.Wait(1000), "the audio of the queue's thread at once");
            var sent = order.ToArray();
            CollectionAssert.AreEqual(new[] { 1000, 1001, 1002 }, sent.Where(s => s >= 1000).ToArray());
            Assert.IsTrue(sent.Count(s => s < 1000) < 10, $"of the video {sent.Count(s => s < 1000)} sent before the audio");
        }

        [TestMethod]
        public async Task OfTwoConnections()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            string answer = await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync());
            StringAssert.Contains(answer, "a=rtcp-fb:96 transport-cc\r\n");
            offerer.SetAnswer(answer);
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var estimates = new ConcurrentQueue<long>();
            offerer.BitrateEstimateChanged += (s, estimate) => estimates.Enqueue(estimate);
            int received = 0;
            answerer.RtpPacketReceived += (s, e) => Interlocked.Increment(ref received);
            // of some 900 kb/s, of a frame of 10 packets each 100 ms, for 3 seconds
            var payload = new byte[1100];
            for (int frame = 0; frame < 30; frame++)
            {
                for (int i = 0; i < 10; i++)
                    offerer.SendRtp(video, payload, (uint)(frame * 9000), i == 9, 96);
                await Task.Delay(100);
            }
            await TestPeers.Until(() => Volatile.Read(ref received) == 300, "the packets, paced");
            await TestPeers.Until(() => !estimates.IsEmpty, "the estimate, of the answerer's feedback");
            Assert.AreNotEqual(600_000, offerer.EstimatedBitrate);
        }

        [TestMethod]
        public async Task HeldBelowThePeersRemb()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling) });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            string offer = await offerer.CreateOfferAsync();
            StringAssert.Contains(offer, "a=rtcp-fb:96 goog-remb\r\n", "of the video it sends");
            offerer.SetAnswer(await answerer.CreateAnswerAsync(offer));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var estimates = new ConcurrentQueue<long>();
            offerer.BitrateEstimateChanged += (s, estimate) => estimates.Enqueue(estimate);
            // a REMB of 200 kb/s: of a mantissa of 200000 >> 2 and an exponent of 2, of the video's source
            byte[] remb = new byte[24];
            remb[0] = 0x80 | 15;
            remb[1] = 206;
            remb[3] = 5;
            remb[4] = 1;
            "REMB".Select(c => (byte)c).ToArray().CopyTo(remb, 12);
            remb[16] = 1;
            int mantissa = 200_000 >> 2;
            remb[17] = (byte)((2 << 2) | (mantissa >> 16));
            remb[18] = (byte)(mantissa >> 8);
            remb[19] = (byte)mantissa;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(remb.AsSpan(20), video.LocalSsrc);
            Assert.IsTrue(answerer.SendRtcp(remb));
            await TestPeers.Until(() => estimates.Contains(200_000), "the estimate of the REMB");
            Assert.AreEqual(200_000, offerer.EstimatedBitrate);
        }

#if NET
        // alone: of the pacers' threads drained of the other tests' too, the queue's depth - and of it what the array pool
        // holds - is of their timing
        [TestMethod, DoNotParallelize]
        public async Task NoAllocationOfSendingPaced()
        {
            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlling), StartBitrate = 5_000_000 });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(SharpICE.IceRole.Controlled) });
            var video = offerer.AddTrack("video", new RtpFormat { PayloadType = 96, Name = "VP8", ClockRate = 90000 });
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await TestPeers.Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            var payload = new byte[1000];
            void Frames(int count)
            {
                for (int frame = 0; frame < count; frame++)
                {
                    for (int i = 0; i < 10; i++)
                        offerer.SendRtp(video, payload, (uint)(frame * 3000), i == 9, 96);
                    Thread.Sleep(2);
                }
            }
            // of a thread of its own, warmed up first: of what the first packets make once, nothing after. Of a round now and
            //  then some 40-56 bytes are counted of the thread of no allocation of ours - none traced of it, every allocation
            //  traced, nor of a GC - so of up to 5 rounds, one of none: an allocation of each packet, or of each few, is of
            //  every round
            var rounds = new List<long>();
            var thread = new Thread(() =>
            {
                Frames(200);
                for (int round = 0; round < 5 && (rounds.Count == 0 || rounds[rounds.Count - 1] != 0); round++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    Frames(300);
                    rounds.Add(GC.GetAllocatedBytesForCurrentThread() - before);
                }
            });
            thread.Start();
            thread.Join();
            Assert.AreEqual(0, rounds[rounds.Count - 1], $"bytes of each 3000 packets: {string.Join(", ", rounds)}");
        }

        [TestMethod]
        public void NoAllocationOfFeedback()
        {
            var estimator = new BandwidthEstimator(600_000, 30_000, 10_000_000);
            var arrivals = new TransportFeedback();
            var packet = new byte[TransportFeedback.MaxLength];
            ushort sequence = 0;
            long now = 1_000_000;
            void Round()
            {
                for (int i = 0; i < 50; i++, sequence++, now += 1000)
                {
                    estimator.Sent(sequence, 1000, now);
                    arrivals.Record(sequence, 1, now + 20_000);
                }
                int length = arrivals.Write(packet, 2);
                estimator.OnFeedback(packet.AsSpan(0, length), now);
            }
            for (int i = 0; i < 100; i++)
                Round();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                Round();
            Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
#endif
    }
}
