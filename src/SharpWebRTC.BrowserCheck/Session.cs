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

using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.BrowserCheck
{
    /// <summary>
    /// The polite side of perfect negotiation over a page's WebSocket: if the page's offer arrives while its own is under way,
    /// it rolls back and answers. Messages from the page are handled one at a time, in order, and anything sent in response
    /// goes out before the next is handled: the signaling channel preserves the order of each side's messages, as the
    /// pattern requires. Packets of the page's first video are sent back on each track the page asks for; what was received
    /// on each track is reported twice a second.
    /// </summary>
    internal sealed class Session
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly WebSocket _socket;
        private readonly TaskCompletionSource<bool> _result;
        private readonly bool _verbose;
        private readonly SemaphoreSlim _steps = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _sending = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<MediaTrack, int> _packets = new ConcurrentDictionary<MediaTrack, int>();
        private readonly List<MediaTrack> _forwards = new List<MediaTrack>();
        private PeerConnection _connection;
        private volatile MediaTrack _source;
        private int _rollbacks;
        private int _offers;
        private int _forwarded;
        private int _estimates;
        // for the page's first video, while lossy: the packets dropped (each only once), and which of them arrived again
        private readonly ConcurrentDictionary<(uint, ushort), bool> _dropped = new ConcurrentDictionary<(uint, ushort), bool>();
        private volatile bool _lossy;
        // the requested loss rate: one packet in this many
        private volatile int _lossOfEach = 20;
        // for what is sent back, while lossy: one packet in 20 is lost the first time it is sent
        private volatile bool _lossyOut;
        private readonly ConcurrentDictionary<ushort, bool> _droppedOut = new ConcurrentDictionary<ushort, bool>();
        private int _recovered;
        // for each source, the last sequence number delivered, and how many were delivered out of order
        private readonly ConcurrentDictionary<uint, ushort> _last = new ConcurrentDictionary<uint, ushort>();
        private int _outOfOrder;
        // for simulcast, the packet count of each layer of each track, and each layer's source
        private readonly ConcurrentDictionary<(MediaTrack, string), int> _layerPackets = new ConcurrentDictionary<(MediaTrack, string), int>();
        private readonly ConcurrentDictionary<(MediaTrack, string), uint> _layerSources = new ConcurrentDictionary<(MediaTrack, string), uint>();
        private readonly Random _random = new Random(1);

        public Session(WebSocket socket, TaskCompletionSource<bool> result, bool verbose)
        {
            _socket = socket;
            _result = result;
            _verbose = verbose;
        }

        public async Task RunAsync()
        {
            Console.WriteLine("The page connected");
            using var connection = _connection = new PeerConnection(new PeerConnectionOptions
            {
                Trace = _verbose ? (Action<string>)(line => Console.WriteLine("  " + line)) : null,
                // deliver in order, even though lost packets arrive again later
                ReorderDelay = TimeSpan.FromMilliseconds(300),
            });
            connection.TrackAdded += (s, track) =>
            {
                Console.WriteLine($"Track added: {track.Kind} {track.Mid}, {track.CurrentDirection}");
                if (track.Kind == "video" && _source == null)
                    _source = track;
            };
            connection.RtpPacketReceived += OnRtp;
            // echo the messages on each channel the page opens
            connection.DataChannelReceived += (s, e) =>
            {
                var channel = e.Channel;
                Console.WriteLine($"Data channel of the page: '{channel.Label}', id {channel.Id}");
                channel.MessageReceived += (_, m) =>
                {
                    if (m.IsBinary)
                        channel.Send(m.Data.Span);
                    else
                        channel.Send(m.Text);
                };
            };
            // when the page requests a key frame on a track sent back to it, request one from the page
            connection.KeyFrameRequested += (s, track) =>
            {
                var source = _source;
                if (source != null)
                    connection.RequestKeyFrame(source);
            };
            connection.NegotiationNeeded += async (s, e) => await Step("negotiation needed", Offer);
            connection.StateChanged += (s, state) => Console.WriteLine($"Connection {state}");
            connection.BitrateEstimateChanged += (s, estimate) => Interlocked.Increment(ref _estimates);
            connection.DropOutgoing = sequence =>
            {
                if (!_lossyOut || _droppedOut.ContainsKey(sequence))
                    return false;
                lock (_random)
                {
                    if (_random.Next(20) != 0)
                        return false;
                }
                return _droppedOut.TryAdd(sequence, true);
            };
            // while lossy, one packet in 20 of the page's first video (one in 7 during the FEC check) is lost the first time it arrives
            connection.DropIncoming = (ssrc, sequence) =>
            {
                var source = _source;
                if (!_lossy || source == null || !source.Ssrcs.Contains(ssrc) || _dropped.ContainsKey((ssrc, sequence)))
                    return false;
                lock (_random)
                {
                    if (_random.Next(_lossOfEach) != 0)
                        return false;
                }
                return _dropped.TryAdd((ssrc, sequence), true);
            };

            using var reports = new Timer(_ => _ = Report(), null, 500, 500);
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    string message = await ReceiveAsync();
                    if (message == null)
                        break;
                    using var document = JsonDocument.Parse(message);
                    var root = document.RootElement.Clone();
                    // one at a time, in the order they came
                    await Step(root.GetProperty("type").GetString(), () => Handle(root));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"The page's socket: {ex.Message}");
            }
            Console.WriteLine("The page left");
        }

        private async Task Step(string what, Func<Task> step)
        {
            await _steps.WaitAsync();
            try
            {
                await step();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED of {what}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _steps.Release();
            }
        }

        private async Task Offer()
        {
            if (_connection.SignalingState != SignalingState.Stable)
                return;
            string offer = await _connection.CreateOfferAsync();
            Interlocked.Increment(ref _offers);
            Console.WriteLine("Offers");
            await Send(new { type = "offer", sdp = offer });
        }

        private async Task Handle(JsonElement message)
        {
            switch (message.GetProperty("type").GetString())
            {
                case "offer":
                    if (_connection.SignalingState == SignalingState.HaveLocalOffer)
                    {
                        // glare, as the polite side: roll back its own offer and answer the page's
                        _connection.Rollback();
                        Interlocked.Increment(ref _rollbacks);
                        Console.WriteLine("Glare: rolled back its offer");
                    }
                    string answer = await _connection.CreateAnswerAsync(message.GetProperty("sdp").GetString());
                    Console.WriteLine("Answers the page's offer");
                    await Send(new { type = "answer", sdp = answer });
                    break;
                case "answer":
                    if (_connection.SignalingState == SignalingState.HaveLocalOffer)
                    {
                        _connection.SetAnswer(message.GetProperty("sdp").GetString());
                        Console.WriteLine("The page answered");
                    }
                    break;
                case "candidate":
                    _connection.AddRemoteCandidate(message.GetProperty("candidate").GetString());
                    break;
                case "add-track":
                    AddTrack();
                    break;
                case "add-simulcast":
                    AddTrack(new[] { "q", "h", "f" });
                    break;
                case "lossy":
                    _lossy = message.GetProperty("on").GetBoolean();
                    Console.WriteLine($"Lossy: {_lossy}");
                    break;
                case "fec":
                    // make the page's first video lossy and the round trip the page measures longer, so that the page uses FEC
                    _lossy = message.GetProperty("on").GetBoolean();
                    _connection.ReportDelay = _lossy ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero;
                    _connection.Nacking = !_lossy;
                    _lossOfEach = _lossy ? 7 : 20;
                    Console.WriteLine($"FEC asked for: {_lossy}");
                    break;
                case "lossy-out":
                    _lossyOut = message.GetProperty("on").GetBoolean();
                    Console.WriteLine($"Lossy of what is sent: {_lossyOut}");
                    break;
                case "data-channel":
                    var created = _connection.CreateDataChannel("of SharpWebRTC");
                    created.Opened += (s, e) => created.Send("hello of SharpWebRTC");
                    Console.WriteLine($"Opens a data channel, id {created.Id}");
                    break;
                case "log":
                    Console.WriteLine("page: " + message.GetProperty("text").GetString());
                    break;
                case "result":
                    bool ok = message.GetProperty("ok").GetBoolean();
                    Console.WriteLine();
                    foreach (var check in message.GetProperty("checks").EnumerateArray())
                        Console.WriteLine($"{(check.GetProperty("ok").GetBoolean() ? "PASS" : "FAIL")}  {check.GetProperty("name").GetString()}: {check.GetProperty("detail").GetString()}");
                    Console.WriteLine($"of {message.GetProperty("browser").GetString()}");
                    _result.TrySetResult(ok);
                    break;
            }
        }

        // adds a track that sends the page's first video back, in its negotiated formats; sendrecv, because once the page
        // adds a video of its own, the browser's addTrack reuses this transceiver (WebRTC 5.1, addTrack) and sends on it
        private void AddTrack(string[] rids = null)
        {
            var source = _source ?? throw new InvalidOperationException("Of no video of the page's yet, nothing to send back.");
            var formats = source.Formats.Select(f => new RtpFormat { PayloadType = f.PayloadType, Name = f.Name, ClockRate = f.ClockRate, Channels = f.Channels, Parameters = f.Parameters }).ToArray();
            // for simulcast, every layer carries the same video; only the layers the page accepts are sent
            var track = rids != null ? _connection.AddTrack("video", MediaDirection.SendOnly, rids, formats) : _connection.AddTrack("video", MediaDirection.SendRecv, formats);
            lock (_forwards)
                _forwards.Add(track);
            Console.WriteLine($"Adds a track, of {string.Join(", ", formats.Select(f => f.ToString()))}");
        }

        private void OnRtp(object sender, RtpPacketEventArgs e)
        {
            _packets.AddOrUpdate(e.Track, 1, (track, count) => count + 1);
            if (e.Rid != null)
            {
                _layerPackets.AddOrUpdate((e.Track, e.Rid), 1, (key, count) => count + 1);
                _layerSources[(e.Track, e.Rid)] = e.Ssrc;
            }
            if (_last.TryGetValue(e.Ssrc, out ushort last) && (short)(ushort)(e.SequenceNumber - last) <= 0)
                Interlocked.Increment(ref _outOfOrder);
            _last[e.Ssrc] = e.SequenceNumber;
            if (_dropped.TryGetValue((e.Ssrc, e.SequenceNumber), out bool pending) && pending && _dropped.TryUpdate((e.Ssrc, e.SequenceNumber), false, true))
                Interlocked.Increment(ref _recovered);
            if (e.Track != _source)
                return;
            MediaTrack[] forwards;
            lock (_forwards)
                forwards = _forwards.Where(t => t.IsSending).ToArray();
            if (forwards.Length == 0)
                return;
            var payload = new ReadOnlySpan<byte>(e.Buffer, e.PayloadOffset, e.PayloadCount);
            foreach (var track in forwards)
            {
                if (track.SendRids.Count > 0)
                {
                    foreach (string rid in track.SendRids)
                        _connection.SendRtp(track, rid, payload, e.Timestamp, e.Marker, e.PayloadType);
                }
                else if (_connection.SendRtp(track, payload, e.Timestamp, e.Marker, e.PayloadType))
                {
                    Interlocked.Increment(ref _forwarded);
                }
            }
        }

        private async Task Report()
        {
            var connection = _connection;
            if (connection == null || _socket.State != WebSocketState.Open)
                return;
            try
            {
                await Send(new
                {
                    type = "report",
                    signaling = connection.SignalingState.ToString(),
                    state = connection.State.ToString(),
                    rollbacks = Volatile.Read(ref _rollbacks),
                    offers = Volatile.Read(ref _offers),
                    forwarded = Volatile.Read(ref _forwarded),
                    estimate = connection.EstimatedBitrate,
                    estimates = Volatile.Read(ref _estimates),
                    dropped = _dropped.Count,
                    recovered = Volatile.Read(ref _recovered),
                    outOfOrder = Volatile.Read(ref _outOfOrder),
                    droppedOut = _droppedOut.Count,
                    rtxSent = Volatile.Read(ref connection._rtxSent),
                    redReceived = Volatile.Read(ref connection._redReceived),
                    fecReceived = Volatile.Read(ref connection._fecReceived),
                    stats = Stats(connection.GetStats()),
                    fecRecovered = Volatile.Read(ref connection._fecRecovered),
                    tracks = connection.Tracks.Select(t => new
                    {
                        mid = t.Mid,
                        kind = t.Kind,
                        direction = t.CurrentDirection?.ToString(),
                        stopped = t.IsStopped,
                        packets = _packets.TryGetValue(t, out int count) ? count : 0,
                        ssrcs = t.Ssrcs,
                        formats = t.Formats.Select(f => f.ToString()).ToArray(),
                        rids = t.Rids,
                        layers = t.Rids.ToDictionary(r => r, r => _layerPackets.TryGetValue((t, r), out int n) ? n : 0),
                        layerSources = t.Rids.ToDictionary(r => r, r => _layerSources.TryGetValue((t, r), out uint s) ? s : 0),
                    }).ToArray(),
                });
            }
            catch (Exception)
            {
            }
        }

        // the stats that the page compares with its own
        private static object Stats(PeerConnectionStats stats) => new
        {
            roundTripTime = stats.RoundTripTime?.TotalSeconds,
            inbound = stats.Inbound.Select(i => new { ssrc = i.Ssrc, mid = i.Track.Mid, packets = i.PacketsReceived, bytes = i.BytesReceived, lost = i.PacketsLost, nacks = i.NacksSent, rtx = i.RetransmittedPacketsReceived }).ToArray(),
            outbound = stats.Outbound.Select(o => new { ssrc = o.Ssrc, mid = o.Track.Mid, rid = o.Rid, packets = o.PacketsSent, retransmitted = o.RetransmittedPacketsSent, nacks = o.NacksReceived, rtt = o.RoundTripTime?.TotalSeconds }).ToArray(),
        };

        private async Task Send(object message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Json));
            await _sending.WaitAsync();
            try
            {
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally
            {
                _sending.Release();
            }
        }

        private async Task<string> ReceiveAsync()
        {
            var buffer = new byte[16384];
            using var message = new MemoryStream();
            while (true)
            {
                var received = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close)
                    return null;
                message.Write(buffer, 0, received.Count);
                if (message.Length > 1 << 20)
                    throw new InvalidDataException("A message of more than 1 MB.");
                if (received.EndOfMessage)
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }
}
