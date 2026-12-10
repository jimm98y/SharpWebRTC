using SharpICE;
using SharpWebRTC.SDP;
using SharpWHIP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// WHIP's and WHEP's HTTP signalling: a client and an endpoint on an in-memory HTTP server (the offer and the answer, the
    /// session's Location and Link headers, candidates trickled and the session ended) with peer connections that connect, and
    /// the requests an endpoint refuses.
    /// </summary>
    [TestClass]
    public class TestWhipWhep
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

        private static RtpFormat H264(int payloadType, string profile) => new RtpFormat { PayloadType = payloadType, Name = "H264", ClockRate = 90000, Parameters = $"level-asymmetry-allowed=1;packetization-mode=1;profile-level-id={profile}" };

        /// <summary>The sessions of a WHEP endpoint: for each offer, a peer connection that sends a camera's High profile.</summary>
        private sealed class Sessions : IHttpSignalingHandler
        {
            public readonly ConcurrentDictionary<string, PeerConnection> Connections = new ConcurrentDictionary<string, PeerConnection>();
            public readonly ConcurrentDictionary<string, MediaTrack> Tracks = new ConcurrentDictionary<string, MediaTrack>();
            public readonly ConcurrentQueue<string> Trickled = new ConcurrentQueue<string>();
            public string Resource;
            private int _next;

            public async Task<HttpSignalingSession> CreateSessionAsync(string resource, string offer, CancellationToken cancellationToken)
            {
                if (resource == "busy")
                    throw new HttpSignalingException(503, "No room.", TimeSpan.FromSeconds(2));
                Resource = resource;
                var connection = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlled) });
                // as the proxy offers a camera: the camera's own profile, plus Constrained Baseline for a browser that plays only that
                var track = connection.AddTrack("video", MediaDirection.SendOnly, H264(100, "64001f"), H264(127, "42e01f"));
                string id = Interlocked.Increment(ref _next).ToString();
                string answer = await connection.CreateAnswerAsync(offer, cancellationToken);
                Connections[id] = connection;
                Tracks[id] = track;
                return new HttpSignalingSession { Location = "sessions/" + id, Answer = answer };
            }

            public async Task<TrickleIceFragment> TrickleAsync(string session, TrickleIceFragment fragment, string ifMatch, CancellationToken cancellationToken)
            {
                if (!Connections.TryGetValue(session, out var connection))
                    throw new HttpSignalingException(404, "No such session.");
                var remote = connection.RemoteDescription;
                string ufrag = remote.GetAttribute(remote.Media.First(m => m.Port != 0), "ice-ufrag");
                TrickleIceFragment restarted = null;
                if (fragment.Ufrag != null && fragment.Ufrag != ufrag)
                {
                    if (ifMatch != "*")
                        throw new HttpSignalingException(412, "Of the credentials of before a restart.");
                    // the client's previous offer with its new credentials, answered with the agent's new ones
                    string answer = await connection.CreateAnswerAsync(fragment.ApplyTo(remote.ToString()), cancellationToken);
                    restarted = TrickleIceFragment.Parse(answer);
                }
                foreach (string candidate in fragment.Candidates)
                    Trickled.Enqueue(candidate);
                return restarted;
            }

            public Task DeleteSessionAsync(string session, CancellationToken cancellationToken)
            {
                if (!Connections.TryRemove(session, out var connection))
                    throw new HttpSignalingException(404, "No such session.");
                connection.Close();
                return Task.CompletedTask;
            }
        }

        /// <summary>An in-memory HTTP server: "/whep/sessions/{id}" is a session, "/whep/{resource}" the endpoint.</summary>
        private sealed class Server : HttpMessageHandler
        {
            private readonly HttpSignalingEndpoint _endpoint;
            private readonly IHttpSignalingHandler _handler;
            public readonly List<HttpRequestMessage> Requests = new List<HttpRequestMessage>();

            /// <summary>Whether its 201 leaves out the Location, as go2rtc's WHEP does.</summary>
            public bool NoLocation { get; set; }

            public Server(HttpSignalingEndpoint endpoint, IHttpSignalingHandler handler)
            {
                _endpoint = endpoint;
                _handler = handler;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                string[] segments = request.RequestUri.AbsolutePath.Trim('/').Split('/');
                var signalling = new HttpSignalingRequest
                {
                    Method = request.Method.Method,
                    ContentType = request.Content?.Headers.ContentType?.ToString(),
                    Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(),
                    IfMatch = request.Headers.TryGetValues("If-Match", out var ifMatch) ? string.Join(", ", ifMatch) : null,
                    Resource = segments.Length == 2 ? Uri.UnescapeDataString(segments[1]) : null,
                    Session = segments.Length == 3 && segments[1] == "sessions" ? segments[2] : null,
                };
                var result = await _endpoint.HandleAsync(signalling, _handler, cancellationToken);
                var response = new HttpResponseMessage((HttpStatusCode)result.StatusCode) { RequestMessage = request };
                if (result.Body != null)
                {
                    response.Content = new StringContent(result.Body, Encoding.UTF8);
                    response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(result.ContentType);
                }
                foreach (var header in result.Headers)
                {
                    if (NoLocation && header.Key == "Location")
                        continue;
                    if (!response.Headers.TryAddWithoutValidation(header.Key, header.Value))
                        (response.Content ??= new ByteArrayContent(new byte[0])).Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                return response;
            }
        }

        [TestMethod]
        public async Task PlaysOfAWhepEndpoint()
        {
            var sessions = new Sessions();
            var endpoint = new WhepEndpoint();
            endpoint.StunServers.Add("stun:stun.example.com:3478");
            endpoint.TurnServers.Add(new IceTurnServer { Uri = "turn:turn.example.com:3478?transport=udp", Username = "user", Password = "pa\"ss" });
            var server = new Server(endpoint, sessions);
            using var http = new HttpClient(server);
            using var client = new WhepClient(new Uri("http://localhost/whep/cam%201"), http) { BearerToken = "secret" };
            using var viewer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlling) });
            // a browser's order: Constrained Baseline first, High after it
            viewer.AddTrack("video", MediaDirection.RecvOnly, H264(102, "42e01f"), H264(112, "64001f"));

            await client.ConnectAsync(viewer);

            Assert.AreEqual("cam 1", sessions.Resource);
            Assert.AreEqual(new Uri("http://localhost/whep/sessions/1"), client.SessionUrl);
            Assert.IsNotNull(client.ETag);
            Assert.AreEqual("Bearer secret", server.Requests[0].Headers.Authorization.ToString());
            CollectionAssert.AreEqual(new[] { "stun:stun.example.com:3478" }, client.StunServers);
            Assert.AreEqual("turn:turn.example.com:3478?transport=udp", client.TurnServers.Single().Uri);
            Assert.AreEqual("user", client.TurnServers.Single().Username);
            Assert.AreEqual("pa\"ss", client.TurnServers.Single().Password);

            var sender = sessions.Connections["1"];
            await Until(() => viewer.State == PeerConnectionState.Connected && sender.State == PeerConnectionState.Connected, "both to connect");
            // the camera's High profile is sent with the viewer's High format, not the Constrained Baseline listed first in its offer
            Assert.AreEqual(112, sessions.Tracks["1"].Formats[0].PayloadType);

            string viewerUfrag = viewer.IceAgent.LocalUfrag;
            var fragment = new TrickleIceFragment { Ufrag = viewerUfrag, Password = "p" };
            fragment.Media.Add(new TrickleIceMedia { Mid = "0", MediaLine = "video 9 UDP/TLS/RTP/SAVPF 102", Candidates = { "candidate:1 1 udp 2130706431 192.0.2.1 50000 typ host" } });
            await client.TrickleAsync(fragment);
            CollectionAssert.AreEqual(new[] { "candidate:1 1 udp 2130706431 192.0.2.1 50000 typ host" }, sessions.Trickled.ToArray());
            Assert.AreEqual(client.ETag, server.Requests.Last().Headers.GetValues("If-Match").Single());

            // an ICE restart: new credentials on both sides and a pair using them, with the DTLS association and the session unchanged
            string etag = client.ETag;
            var selected = sender.IceAgent.SelectedPair;
            string senderUfrag = sender.IceAgent.LocalUfrag;
            await client.RestartIceAsync(viewer);
            Assert.AreEqual("*", server.Requests.Last().Headers.GetValues("If-Match").Single());
            Assert.AreNotEqual(viewerUfrag, viewer.IceAgent.LocalUfrag);
            Assert.AreNotEqual(senderUfrag, sender.IceAgent.LocalUfrag);
            Assert.AreEqual(HttpSignalingEndpoint.ETagOf(sender.IceAgent.LocalUfrag), client.ETag);
            Assert.AreNotEqual(etag, client.ETag);
            await Until(() => sender.IceAgent.SelectedPair != selected && sender.IceAgent.SelectedPair?.Nominated == true, "a pair of the new credentials");
            Assert.AreEqual(PeerConnectionState.Connected, sender.State);
            Assert.AreEqual(PeerConnectionState.Connected, viewer.State);
            Assert.AreSame(sender, sessions.Connections["1"]);

            // candidates with the credentials from before the restart are refused, as for a stale ETag
            var stale = await Assert.ThrowsExactlyAsync<HttpSignalingException>(() => client.TrickleAsync(fragment));
            Assert.AreEqual(412, stale.StatusCode);

            await client.DisconnectAsync();
            Assert.IsNull(client.SessionUrl);
            Assert.IsFalse(sessions.Connections.ContainsKey("1"));
            Assert.AreEqual(PeerConnectionState.Closed, sender.State);
            // with no session, it does nothing
            await client.DisconnectAsync();
        }

        [TestMethod]
        public async Task RefusesWhatItDoesNotTake()
        {
            var sessions = new Sessions();
            var whep = new WhepEndpoint();
            using var sending = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlling) });
            sending.AddTrack("video", MediaDirection.SendOnly, H264(102, "42e01f"));
            string sendingOffer = await sending.CreateOfferAsync();
            using var receiving = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlling) });
            receiving.AddTrack("video", MediaDirection.RecvOnly, H264(102, "42e01f"));
            string receivingOffer = await receiving.CreateOfferAsync();

            async Task<HttpSignalingResponse> Handle(HttpSignalingEndpoint endpoint, string method, string contentType, string body, string session = null)
                => await endpoint.HandleAsync(new HttpSignalingRequest { Method = method, ContentType = contentType, Body = body, Resource = "cam", Session = session }, sessions);

            Assert.AreEqual(415, (await Handle(whep, "POST", "text/plain", receivingOffer)).StatusCode);
            Assert.AreEqual(400, (await Handle(whep, "POST", "application/sdp", "")).StatusCode);
            // WHEP plays, so an offer that only sends is invalid; WHIP publishes, so an offer that only receives is invalid
            Assert.AreEqual(400, (await Handle(whep, "POST", "application/sdp", sendingOffer)).StatusCode);
            Assert.AreEqual(400, (await Handle(new WhipEndpoint(), "POST", "application/sdp; charset=utf-8", receivingOffer)).StatusCode);
            Assert.AreEqual(0, sessions.Connections.Count);

            var notAllowed = await Handle(whep, "PATCH", TrickleIceFragment.ContentType, "a=ice-ufrag:u\r\n");
            Assert.AreEqual(405, notAllowed.StatusCode);
            Assert.AreEqual("POST, OPTIONS", notAllowed.Headers.Single(h => h.Key == "Allow").Value);
            Assert.AreEqual(405, (await Handle(whep, "POST", "application/sdp", receivingOffer, session: "1")).StatusCode);
            Assert.AreEqual(415, (await Handle(whep, "PATCH", "application/sdp", "a=ice-ufrag:u\r\n", session: "1")).StatusCode);
            Assert.AreEqual(404, (await Handle(whep, "DELETE", null, null, session: "9")).StatusCode);

            var options = await Handle(whep, "OPTIONS", null, null);
            Assert.AreEqual(204, options.StatusCode);
            Assert.AreEqual("application/sdp", options.Headers.Single(h => h.Key == "Accept-Post").Value);
            Assert.AreEqual(TrickleIceFragment.ContentType, (await Handle(whep, "OPTIONS", null, null, session: "1")).Headers.Single(h => h.Key == "Accept-Patch").Value);

            // the handler's error gives its status and Retry-After; a client gets the same in its exception
            var busy = await whep.HandleAsync(new HttpSignalingRequest { Method = "POST", ContentType = "application/sdp", Body = receivingOffer, Resource = "busy" }, sessions);
            Assert.AreEqual(503, busy.StatusCode);
            Assert.AreEqual("2", busy.Headers.Single(h => h.Key == "Retry-After").Value);
            using var http = new HttpClient(new Server(whep, sessions));
            using var client = new WhepClient(new Uri("http://localhost/whep/busy"), http);
            var ex = await Assert.ThrowsExactlyAsync<HttpSignalingException>(() => client.SendOfferAsync(receivingOffer));
            Assert.AreEqual(503, ex.StatusCode);
            Assert.AreEqual(TimeSpan.FromSeconds(2), ex.RetryAfter);
            Assert.IsNull(client.SessionUrl);
        }

        [TestMethod]
        public async Task TellsOfIceServersOfCredentialsOfEachResponse()
        {
            var sessions = new Sessions();
            int made = 0;
            var whep = new WhepEndpoint
            {
                TurnServersOf = () => new[] { new IceTurnServer { Uri = "turn:gateway.example:3478?transport=udp", Username = "u" + ++made, Password = "p" + made } },
            };
            whep.StunServers.Add("stun:stun.example.com:3478");
            using var receiving = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlling) });
            receiving.AddTrack("video", MediaDirection.RecvOnly, H264(102, "42e01f"));
            string offer = await receiving.CreateOfferAsync();

            List<IceTurnServer> TurnServersOf(HttpSignalingResponse response)
            {
                var turn = new List<IceTurnServer>();
                var stun = new List<string>();
                IceServerLinks.Parse(response.Headers.Where(h => h.Key == "Link").Select(h => h.Value), stun, turn);
                CollectionAssert.AreEqual(new[] { "stun:stun.example.com:3478" }, stun);
                return turn;
            }

            // the endpoint's OPTIONS, before an offer is made, gives credentials of their own
            var options = await whep.HandleAsync(new HttpSignalingRequest { Method = "OPTIONS", Resource = "cam" }, sessions);
            Assert.AreEqual("u1", TurnServersOf(options).Single().Username);
            Assert.AreEqual("p1", TurnServersOf(options).Single().Password);
            // a session's OPTIONS gives none: they belong to the endpoint's
            var ofSession = await whep.HandleAsync(new HttpSignalingRequest { Method = "OPTIONS", Session = "1" }, sessions);
            Assert.IsFalse(ofSession.Headers.Any(h => h.Key == "Link"));

            // the 201 gives new ones
            var created = await whep.HandleAsync(new HttpSignalingRequest { Method = "POST", ContentType = "application/sdp", Body = offer, Resource = "cam" }, sessions);
            Assert.AreEqual(201, created.StatusCode);
            Assert.AreEqual("u2", TurnServersOf(created).Single().Username);
            Assert.AreEqual(2, made);
        }

        [TestMethod]
        public void ParsesAndWritesFragmentsOfTrickleIce()
        {
            string browser = "a=ice-ufrag:EsAw\r\na=ice-pwd:P2uYro0UCOQ4zxjKXaWCBui1\r\na=group:BUNDLE 0 1\r\n"
                + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:0\r\na=candidate:1387637174 1 udp 2122260223 192.0.2.1 61764 typ host generation 0 ufrag EsAw\r\n"
                + "a=candidate:3471623853 1 udp 2122194687 198.51.100.2 61765 typ host generation 0 ufrag EsAw\r\n"
                + "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:1\r\na=end-of-candidates\r\n";
            var fragment = TrickleIceFragment.Parse(browser);
            Assert.AreEqual("EsAw", fragment.Ufrag);
            Assert.AreEqual("P2uYro0UCOQ4zxjKXaWCBui1", fragment.Password);
            Assert.AreEqual(2, fragment.Media.Count);
            Assert.AreEqual("0", fragment.Media[0].Mid);
            Assert.AreEqual("audio 9 UDP/TLS/RTP/SAVPF 111", fragment.Media[0].MediaLine);
            Assert.AreEqual("candidate:1387637174 1 udp 2122260223 192.0.2.1 61764 typ host generation 0 ufrag EsAw", fragment.Candidates.First());
            Assert.AreEqual(2, fragment.Candidates.Count());
            Assert.IsTrue(fragment.Media[1].EndOfCandidates);

            // written and parsed again, it is the same except for the session's group, which it has no use for
            var again = TrickleIceFragment.Parse(fragment.ToString());
            Assert.AreEqual(browser.Replace("a=group:BUNDLE 0 1\r\n", ""), again.ToString());

            // a candidate with no media description, with LF-only line endings
            var bare = TrickleIceFragment.Parse("a=ice-ufrag:u\na=ice-pwd:p\na=candidate:1 1 udp 1 192.0.2.1 1 typ host\n");
            Assert.AreEqual(1, bare.Candidates.Count());
            Assert.IsNull(bare.Media[0].Mid);
            Assert.ThrowsExactly<FormatException>(() => TrickleIceFragment.Parse("a=candidate:\r\n"));

            // a description with a fragment's credentials and candidates applied: the next version, with none of its own candidates
            string offer = "v=0\r\no=- 42 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\n"
                + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:0\r\na=ice-ufrag:old\r\na=ice-pwd:oldpassword\r\na=candidate:9 1 udp 1 192.0.2.9 9 typ host\r\na=end-of-candidates\r\na=rtpmap:111 opus/48000/2\r\n"
                + "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:1\r\na=ice-ufrag:old\r\na=ice-pwd:oldpassword\r\na=rtpmap:96 VP8/90000\r\n";
            var restart = new TrickleIceFragment { Ufrag = "new", Password = "newpassword" };
            restart.Media.Add(new TrickleIceMedia { Mid = "1", Candidates = { "candidate:2 1 udp 2 198.51.100.2 2 typ host" } });
            Assert.AreEqual("v=0\r\no=- 42 3 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\n"
                + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:0\r\na=ice-ufrag:new\r\na=ice-pwd:newpassword\r\na=rtpmap:111 opus/48000/2\r\n"
                + "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:1\r\na=ice-ufrag:new\r\na=ice-pwd:newpassword\r\na=rtpmap:96 VP8/90000\r\na=candidate:2 1 udp 2 198.51.100.2 2 typ host\r\n",
                restart.ApplyTo(offer));
            Assert.ThrowsExactly<FormatException>(() => TrickleIceFragment.Parse(new string('a', TrickleIceFragment.MaxLength + 1)));
        }

        [TestMethod]
        public async Task PlaysOfAServerOfNoLocation()
        {
            // go2rtc's WHEP answers 201 with no Location: the answer plays, but the session can be neither trickled to nor ended
            var sessions = new Sessions();
            using var http = new HttpClient(new Server(new WhepEndpoint(), sessions) { NoLocation = true });
            using var client = new WhepClient(new Uri("http://localhost/whep/cam"), http);
            using var viewer = new PeerConnection(new PeerConnectionOptions { Ice = TestOfferer.LoopbackIce(IceRole.Controlling) });
            viewer.AddTrack("video", MediaDirection.RecvOnly, H264(102, "42e01f"));

            await client.ConnectAsync(viewer);
            Assert.IsNull(client.SessionUrl);
            var sender = sessions.Connections["1"];
            await Until(() => viewer.State == PeerConnectionState.Connected && sender.State == PeerConnectionState.Connected, "both to connect");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.TrickleAsync(new TrickleIceFragment()));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.RestartIceAsync(viewer));
            // nothing to DELETE
            await client.DisconnectAsync();
            sender.Close();
        }

        [TestMethod]
        public void ParsesIceServersOfLinks()
        {
            var stun = new List<string>();
            var turn = new List<IceTurnServer>();
            IceServerLinks.Parse(new[]
            {
                "<stun:stun.example.net>; rel=\"ice-server\", <https://example.net/>; rel=\"next\"",
                "<turn:turn.example.net?transport=udp>; rel=\"ice-server\"; username=\"user\"; credential=\"a,b;c\"; credential-type=\"password\"",
            }, stun, turn);
            CollectionAssert.AreEqual(new[] { "stun:stun.example.net" }, stun);
            Assert.AreEqual("turn:turn.example.net?transport=udp", turn.Single().Uri);
            Assert.AreEqual("a,b;c", turn.Single().Password);

            // a STUN server given as "host:port" is advertised as "stun:host:port"
            var links = IceServerLinks.Format(new[] { "stun.example.net:3478" }, null).ToList();
            CollectionAssert.AreEqual(new[] { "<stun:stun.example.net:3478>; rel=\"ice-server\"" }, links);
        }
    }
}
