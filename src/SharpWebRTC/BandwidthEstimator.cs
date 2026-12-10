// SharpWebRTC
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;

namespace SharpWebRTC
{
    /// <summary>
    /// What the path takes, of the peer's transport-wide feedback of the packets sent (draft-ietf-rmcat-gcc-02): of the delay
    /// of each group of packets against the group before - its trend, of a linear regression, against a threshold that adapts
    /// - a rate that grows of a path of no queue building and falls to 85% of what arrived once one builds; of the losses, a
    /// rate that falls of more than 10% lost and grows of less than 2%. The estimate is the lower of the two. Of no
    /// allocation: the packets sent are kept in a ring, and the trend's window is of arrays made once.
    /// </summary>
    internal sealed class BandwidthEstimator : IFeedbackReceiver
    {
        private const int RingSize = 4096;
        // packets sent within this long of the first of a group are of the group (GCC 5.2)
        private const long BurstMicroseconds = 5000;
        private const int TrendWindow = 20;
        private const double TrendSmoothing = 0.9;
        private const double TrendGain = 4;

        private readonly long _min;
        private readonly long _max;

        // the packets sent, of their transport-wide sequence numbers: their send time, of microseconds, and their size
        private readonly ushort[] _sequences = new ushort[RingSize];
        private readonly long[] _sentAt = new long[RingSize];
        private readonly int[] _sizes = new int[RingSize];

        // the group being made, and the one before it, of their last send and arrival times
        private long _groupFirstSent = -1, _groupSent, _groupArrived;
        private long _previousSent = -1, _previousArrived;
        private double _accumulatedDelay, _smoothedDelay;
        private readonly double[] _trendTimes = new double[TrendWindow];
        private readonly double[] _trendDelays = new double[TrendWindow];
        private int _trendCount, _trendNext, _deltas;
        private long _firstArrival = -1;

        // the overuse detector (GCC 5.4)
        private double _threshold = 12.5;
        private long _lastThresholdUpdate = -1;
        private double _overuseSince = -1;
        private int _overuseCount;
        private double _previousTrend;
        private Usage _usage = Usage.Normal;

        // the rate of the delay (GCC 5.5), the one of the losses (GCC 6), and what arrived of the last half second
        private double _delayRate, _lossRate;
        private long _lastRateUpdate = -1, _lastLossUpdate = -1;
        private long _ackedBytes, _ackedSince = -1;
        private double _ackedRate;
        private int _lost, _received;

        public BandwidthEstimator(long start, long min, long max)
        {
            _min = Math.Max(1, min);
            _max = Math.Max(_min, max);
            _delayRate = _lossRate = Math.Min(_max, Math.Max(_min, start));
            Estimate = (long)_delayRate;
        }

        private enum Usage { Normal, Overusing, Underusing }

        /// <summary>The estimate, of bits each second.</summary>
        public long Estimate { get; private set; }

        /// <summary>Of each feedback that changed the estimate: of 5% or more since it was last told of.</summary>
        public bool Changed { get; private set; }

        private long _told;

        /// <summary>A packet sent, of its transport-wide sequence number: its size of bytes, and when it went.</summary>
        public void Sent(ushort sequence, int size, long sentMicroseconds)
        {
            lock (_sequences)
            {
                int slot = sequence % RingSize;
                _sequences[slot] = sequence;
                _sentAt[slot] = sentMicroseconds;
                _sizes[slot] = size;
            }
        }

        private long _now;

        /// <summary>A feedback of the peer's, read: of the time it came, of microseconds of the Stopwatch.</summary>
        public bool OnFeedback(ReadOnlySpan<byte> packet, long nowMicroseconds)
        {
            lock (_sequences)
            {
                _now = nowMicroseconds;
                Changed = false;
                return TransportFeedback.Read(packet, this);
            }
        }

        void IFeedbackReceiver.BeginFeedback()
        {
        }

        // the peer's arrival times are of its clock of 64 ms of 24 bits (TransportFeedback.Read): wrapped each 12.4 days, and
        //  of whatever its clock began of. Of one count of time here, of the first read as ArrivalWrap - not less than 0 of a
        //  reordering about it, so that the -1 of none yet, of the first arrivals of a probe and of the trend, is never one.
        //  Of them read as signed, of a peer's clock past 6.2 days every arrival was less than 0: each the first of the probe,
        //  of no bytes counted, and of the trend, of its times all 0
        private const long ArrivalWrap = 0x1000000L * 64000;
        private long _arrivalOffset, _lastArrival = -1;

        private long Unwrap(long arrival)
        {
            if (_lastArrival < 0)
                _arrivalOffset = ArrivalWrap - arrival;
            arrival += _arrivalOffset;
            if (_lastArrival >= 0)
            {
                long gap = arrival - _lastArrival;
                if (gap < -ArrivalWrap / 2)
                {
                    _arrivalOffset += ArrivalWrap;
                    arrival += ArrivalWrap;
                }
                else if (gap > ArrivalWrap / 2)
                {
                    _arrivalOffset -= ArrivalWrap;
                    arrival -= ArrivalWrap;
                }
            }
            _lastArrival = arrival;
            return arrival;
        }

        void IFeedbackReceiver.Received(ushort sequence, long arrival)
        {
            arrival = Unwrap(arrival);
            int slot = sequence % RingSize;
            if (_sequences[slot] != sequence || _sentAt[slot] == 0)
                return;
            long sent = _sentAt[slot];
            _sentAt[slot] = 0;
            _received++;
            _ackedBytes += _sizes[slot];
            if (_probing && sent >= _probeFrom && sent < _probeTo)
            {
                // of a probe's packets, of the media's sent of it too: what arrived over the span of their arrivals, the first's
                // bytes not of the span
                _probeReceived++;
                if (_probeFirstArrival < 0 || arrival < _probeFirstArrival)
                    _probeFirstArrival = arrival;
                else
                    _probeBytes += _sizes[slot];
                _probeLastArrival = Math.Max(_probeLastArrival, arrival);
            }

            // of packets of one burst, one group; of a packet sent before the group, of a reordering, ignored
            if (_groupFirstSent < 0)
            {
                _groupFirstSent = _groupSent = sent;
                _groupArrived = arrival;
                return;
            }
            if (sent < _groupFirstSent)
                return;
            if (sent - _groupFirstSent <= BurstMicroseconds)
            {
                _groupSent = Math.Max(_groupSent, sent);
                _groupArrived = Math.Max(_groupArrived, arrival);
                return;
            }
            Group(_groupSent, _groupArrived);
            _groupFirstSent = _groupSent = sent;
            _groupArrived = arrival;
        }

        void IFeedbackReceiver.Lost(ushort sequence)
        {
            int slot = sequence % RingSize;
            if (_sequences[slot] != sequence || _sentAt[slot] == 0)
                return;
            // of a packet told of as lost, told of again once it arrives: counted once of either
            _lost++;
            if (_probing && _sentAt[slot] >= _probeFrom && _sentAt[slot] < _probeTo)
                _probeLost++;
        }

        // of a probe (BeginProbe to EndProbe): the packets sent from when it began, what of them arrived, the span of their
        // arrivals, and whether the path overused of it
        private bool _probing, _probeOverused;
        private long _probeFrom, _probeTo, _probeBytes, _probeFirstArrival, _probeLastArrival;
        private int _probeReceived, _probeLost;

        /// <summary>A probe begins: of the packets sent from now, what arrives is measured, until <see cref="EndProbe"/>.</summary>
        public void BeginProbe(long nowMicroseconds)
        {
            lock (_sequences)
            {
                _probing = true;
                _probeOverused = false;
                _probeFrom = nowMicroseconds;
                _probeTo = long.MaxValue;
                _probeBytes = 0;
                _probeFirstArrival = -1;
                _probeLastArrival = 0;
                _probeReceived = _probeLost = 0;
            }
        }

        /// <summary>The probe's packets sent: of those sent from now - the media's alone - nothing measured.</summary>
        public void ProbeSent(long nowMicroseconds)
        {
            lock (_sequences)
                _probeTo = nowMicroseconds;
        }

        /// <summary>
        /// The probe ends, the feedback of its packets come: of no overuse of it, of no more than 2% of them lost, and of 20
        /// of them over 100 ms at least, the rate that arrived - no more than the one probed for - is a rate the path takes,
        /// and the estimate rises to it at once, rather than of 8% a second; else it is as it was. The rate, 0 of none.
        /// </summary>
        public long EndProbe(long bitrate)
        {
            lock (_sequences)
            {
                _probing = false;
                Changed = false;
                long span = _probeLastArrival - _probeFirstArrival;
                if (_probeOverused || _probeReceived < 20 || span < 100_000 || _probeLost * 50 > _probeReceived + _probeLost)
                    return 0;
                double rate = Math.Min(bitrate, _probeBytes * 8 * 1_000_000.0 / span);
                if (rate > _delayRate)
                    _delayRate = Math.Min(_max, rate);
                if (rate > _lossRate)
                    _lossRate = Math.Min(_max, rate);
                Update();
                return (long)rate;
            }
        }

        void IFeedbackReceiver.EndFeedback()
        {
            _feedbacks++;
            UpdateAcked();
            UpdateLossRate();
            UpdateDelayRate();
            Update();
        }

        // the peer's REMB, of bits each second: of 0, none
        private long _remb;
        private long _feedbacks;

        /// <summary>
        /// The peer's REMB (draft-alvestrand-rmcat-remb-03): the most it asks to be sent, of its own estimate - the estimate
        /// of the transport-wide feedback is held below it; of no such feedback, it is the estimate.
        /// </summary>
        public void OnRemb(long bitrate)
        {
            lock (_sequences)
            {
                Changed = false;
                _remb = Math.Max(1, bitrate);
                Update();
            }
        }

        // the estimate, of the rates and the REMB, between the least and the most; told of of 5% or more
        private void Update()
        {
            double rate = _feedbacks > 0 ? Math.Min(_delayRate, _lossRate) : (_remb > 0 ? _remb : _delayRate);
            if (_remb > 0)
                rate = Math.Min(rate, _remb);
            long estimate = (long)Math.Min(_max, Math.Max(_min, rate));
            Estimate = estimate;
            if (_told == 0 || Math.Abs(estimate - _told) * 20 >= _told)
            {
                _told = estimate;
                Changed = true;
            }
        }

        // of a group done, against the one before: the delay it added, its trend over the window, and the overuse of it
        private void Group(long sent, long arrived)
        {
            if (_previousSent < 0)
            {
                _previousSent = sent;
                _previousArrived = arrived;
                return;
            }
            double variation = ((arrived - _previousArrived) - (sent - _previousSent)) / 1000.0;
            _previousSent = sent;
            _previousArrived = arrived;
            if (_firstArrival < 0)
                _firstArrival = arrived;

            _accumulatedDelay += variation;
            _smoothedDelay = TrendSmoothing * _smoothedDelay + (1 - TrendSmoothing) * _accumulatedDelay;
            _trendTimes[_trendNext] = (arrived - _firstArrival) / 1000.0;
            _trendDelays[_trendNext] = _smoothedDelay;
            _trendNext = (_trendNext + 1) % TrendWindow;
            if (_trendCount < TrendWindow)
                _trendCount++;
            if (_deltas < 60)
                _deltas++;
            if (_trendCount < TrendWindow)
                return;

            // the slope of the smoothed delay over its arrival times
            double meanTime = 0, meanDelay = 0;
            for (int i = 0; i < _trendCount; i++)
            {
                meanTime += _trendTimes[i];
                meanDelay += _trendDelays[i];
            }
            meanTime /= _trendCount;
            meanDelay /= _trendCount;
            double numerator = 0, denominator = 0;
            for (int i = 0; i < _trendCount; i++)
            {
                numerator += (_trendTimes[i] - meanTime) * (_trendDelays[i] - meanDelay);
                denominator += (_trendTimes[i] - meanTime) * (_trendTimes[i] - meanTime);
            }
            double slope = denominator == 0 ? 0 : numerator / denominator;
            Detect(_deltas * slope * TrendGain, arrived / 1000.0);
        }

        // the trend against the threshold: of a trend above it for 10 ms and growing, overuse; of one below its negative, underuse
        private void Detect(double trend, double nowMilliseconds)
        {
            if (trend > _threshold)
            {
                if (_overuseSince < 0)
                    _overuseSince = nowMilliseconds;
                _overuseCount++;
                if (nowMilliseconds - _overuseSince > 10 && _overuseCount > 1 && trend >= _previousTrend)
                {
                    _overuseSince = -1;
                    _overuseCount = 0;
                    _usage = Usage.Overusing;
                    _probeOverused |= _probing;
                }
            }
            else if (trend < -_threshold)
            {
                _overuseSince = -1;
                _overuseCount = 0;
                _usage = Usage.Underusing;
            }
            else
            {
                _overuseSince = -1;
                _overuseCount = 0;
                _usage = Usage.Normal;
            }
            _previousTrend = trend;

            // the threshold follows the trend, slower up than down (GCC 5.4); of a trend far above it, as of a spike, not
            long now = (long)nowMilliseconds;
            if (_lastThresholdUpdate < 0)
                _lastThresholdUpdate = now;
            double magnitude = Math.Abs(trend);
            if (magnitude <= _threshold + 15)
            {
                double k = magnitude < _threshold ? 0.039 : 0.0087;
                double elapsed = Math.Min(now - _lastThresholdUpdate, 100);
                _threshold = Math.Min(600, Math.Max(6, _threshold + k * (magnitude - _threshold) * elapsed));
            }
            _lastThresholdUpdate = now;
        }

        // what the peer said arrived, of the last half second at least
        private void UpdateAcked()
        {
            if (_ackedSince < 0)
                _ackedSince = _now;
            long elapsed = _now - _ackedSince;
            if (elapsed >= 500_000)
            {
                double rate = _ackedBytes * 8 * 1_000_000.0 / elapsed;
                _ackedRate = _ackedRate == 0 ? rate : 0.5 * _ackedRate + 0.5 * rate;
                _ackedBytes = 0;
                _ackedSince = _now;
            }
        }

        // of the delay (GCC 5.5): of overuse, 85% of what arrived; of a path of no queue, up 8% each second; of underuse, held
        private void UpdateDelayRate()
        {
            if (_lastRateUpdate < 0)
                _lastRateUpdate = _now;
            double seconds = Math.Min(1, (_now - _lastRateUpdate) / 1_000_000.0);
            _lastRateUpdate = _now;
            switch (_usage)
            {
                case Usage.Overusing:
                    double decreased = 0.85 * (_ackedRate > 0 ? _ackedRate : _delayRate);
                    if (decreased < _delayRate)
                        _delayRate = decreased;
                    _usage = Usage.Normal;
                    _holdUntil = _now + 500_000;
                    break;
                case Usage.Normal:
                    if (_now < _holdUntil)
                        break;
                    // grown to no more than half again what arrives, a rate the path has shown it takes - of a growth alone, as
                    //  libwebrtc's AimdRateControl has it: a rate above it is kept, not cut, of a probe's that showed the path
                    //  takes it, or of a sender that sends less than it may for a while (a camera's stream forwarded); it falls
                    //  of overuse and of losses alone
                    double grown = _delayRate * Math.Pow(1.08, seconds);
                    if (_ackedRate > 0)
                        grown = Math.Min(grown, Math.Max(_delayRate, 1.5 * _ackedRate + 10_000));
                    _delayRate = grown;
                    break;
            }
            _delayRate = Math.Min(_max, Math.Max(_min, _delayRate));
        }

        private long _holdUntil;

        // of the losses (GCC 6), of 20 packets told of at least and once in 300 ms: of more than 10%, down by half the loss;
        // of less than 2%, up 5%, to the delay's rate - and as the delay's, to no more than half again what arrives: of a
        // sender that sends less than it may once its losses cut it, a rate it has not shown the path takes again is not
        // grown back to of 5% each 300 ms, but of a probe
        private void UpdateLossRate()
        {
            int total = _lost + _received;
            if (total < 20 || (_lastLossUpdate >= 0 && _now - _lastLossUpdate < 300_000))
                return;
            double loss = (double)_lost / total;
            if (loss > 0.10)
                _lossRate *= 1 - 0.5 * loss;
            else if (loss < 0.02)
            {
                double grown = Math.Min(_lossRate * 1.05, Math.Max(_lossRate, _delayRate)); // up to the delay's, as the estimate is the lower
                if (_ackedRate > 0)
                    grown = Math.Min(grown, Math.Max(_lossRate, 1.5 * _ackedRate + 10_000));
                _lossRate = grown;
            }
            _lossRate = Math.Min(_max, Math.Max(_min, _lossRate));
            _lost = 0;
            _received = 0;
            _lastLossUpdate = _now;
        }
    }
}
