// SharpWHIP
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

using SharpICE;
using SharpWebRTC.SDP;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWHIP
{
    /// <summary>
    /// The HTTP handling of a WHIP or WHEP endpoint and its sessions, for use with any HTTP server: the server routes a
    /// request (the endpoint's URL to its resource, a session's URL to the session) and sends the response this returns.
    /// POST to the endpoint with an "application/sdp" offer: 201 with the session's answer and its Location. PATCH to a
    /// session with a trickle ICE fragment: 204. DELETE: 200. OPTIONS: 204 listing what it accepts; any other method: 405.
    /// CORS and authentication are left to the server.
    /// </summary>
    public abstract class HttpSignalingEndpoint
    {
        /// <summary>The STUN servers listed in the Link headers when a session is created (RFC 9725 4.6), as "stun:host:port".</summary>
        public List<string> StunServers { get; } = new List<string>();

        /// <summary>The TURN servers listed in the Link headers when a session is created, with their credentials.</summary>
        public List<IceTurnServer> TurnServers { get; } = new List<IceTurnServer>();

        /// <summary>
        /// For each response that lists ICE servers, TURN servers with credentials created for that response (for a TURN
        /// server with short-lived credentials, <c>SharpTURN.TurnRestCredentials</c>), listed after <see cref="TurnServers"/>;
        /// if null, none.
        /// </summary>
        public Func<IEnumerable<IceTurnServer>> TurnServersOf { get; set; }

        // adds the ICE servers' Link headers: on a 201 and on the endpoint's OPTIONS, so that a client knows them before it
        //  gathers the candidates for the offer it will send
        private void AddIceServerLinks(HttpSignalingResponse response)
        {
            var turnServers = TurnServersOf != null ? TurnServers.Concat(TurnServersOf() ?? Enumerable.Empty<IceTurnServer>()) : TurnServers;
            foreach (string link in IceServerLinks.Format(StunServers, turnServers))
                response.Headers.Add(new KeyValuePair<string, string>("Link", link));
        }

        /// <summary>
        /// Returns why this endpoint rejects an offer (for WHIP, an offer that sends nothing; for WHEP, one that receives
        /// nothing), or null if it accepts it.
        /// </summary>
        protected abstract string CheckOffer(SessionDescription offer);

        public async Task<HttpSignalingResponse> HandleAsync(HttpSignalingRequest request, IHttpSignalingHandler handler, CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            bool ofSession = request.Session != null;
            string method = (request.Method ?? string.Empty).ToUpperInvariant();
            try
            {
                switch (method)
                {
                    case "OPTIONS":
                        var options = Options(ofSession);
                        if (!ofSession)
                            AddIceServerLinks(options);
                        return options;
                    case "POST" when !ofSession:
                        return await PostAsync(request, handler, cancellationToken).ConfigureAwait(false);
                    case "PATCH" when ofSession:
                        return await PatchAsync(request, handler, cancellationToken).ConfigureAwait(false);
                    case "DELETE" when ofSession:
                        await handler.DeleteSessionAsync(request.Session, cancellationToken).ConfigureAwait(false);
                        return new HttpSignalingResponse { StatusCode = 200 };
                    default:
                        var notAllowed = Error(405, $"{request.Method} is not allowed of {(ofSession ? "a session" : "the endpoint")}.");
                        notAllowed.Headers.Add(new KeyValuePair<string, string>("Allow", ofSession ? "PATCH, DELETE, OPTIONS" : "POST, OPTIONS"));
                        return notAllowed;
                }
            }
            catch (HttpSignalingException ex)
            {
                var response = Error(ex.StatusCode, ex.Message);
                if (ex.RetryAfter is TimeSpan retryAfter)
                    response.Headers.Add(new KeyValuePair<string, string>("Retry-After", MediaTypes.Seconds(retryAfter)));
                return response;
            }
        }

        private static HttpSignalingResponse Options(bool ofSession)
        {
            var response = new HttpSignalingResponse { StatusCode = 204 };
            if (ofSession)
            {
                response.Headers.Add(new KeyValuePair<string, string>("Allow", "PATCH, DELETE, OPTIONS"));
                response.Headers.Add(new KeyValuePair<string, string>("Accept-Patch", TrickleIceFragment.ContentType));
            }
            else
            {
                response.Headers.Add(new KeyValuePair<string, string>("Allow", "POST, OPTIONS"));
                response.Headers.Add(new KeyValuePair<string, string>("Accept-Post", MediaTypes.Sdp));
            }
            return response;
        }

        private async Task<HttpSignalingResponse> PostAsync(HttpSignalingRequest request, IHttpSignalingHandler handler, CancellationToken cancellationToken)
        {
            if (!MediaTypes.Is(request.ContentType, MediaTypes.Sdp))
                return Error(415, $"The offer is to be of {MediaTypes.Sdp}.");
            if (string.IsNullOrWhiteSpace(request.Body))
                return Error(400, "The offer is empty.");

            SessionDescription offer;
            try
            {
                offer = SessionDescription.Parse(request.Body);
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException)
            {
                return Error(400, $"The offer is not SDP: {ex.Message}");
            }
            string refused = CheckOffer(offer);
            if (refused != null)
                return Error(400, refused);

            var session = await handler.CreateSessionAsync(request.Resource, request.Body, cancellationToken).ConfigureAwait(false);
            var response = new HttpSignalingResponse { StatusCode = 201, ContentType = MediaTypes.Sdp, Body = session.Answer };
            response.Headers.Add(new KeyValuePair<string, string>("Location", session.Location));
            // the ETag identifies the answer's ICE session (RFC 9725 4.3.1) by its credentials, which an ICE restart changes
            string ufrag = IceUfrag(session.Answer);
            if (ufrag != null)
                response.Headers.Add(new KeyValuePair<string, string>("ETag", ETagOf(ufrag)));
            AddIceServerLinks(response);
            return response;
        }

        private static async Task<HttpSignalingResponse> PatchAsync(HttpSignalingRequest request, IHttpSignalingHandler handler, CancellationToken cancellationToken)
        {
            if (!MediaTypes.Is(request.ContentType, TrickleIceFragment.ContentType))
                return Error(415, $"A PATCH is to be of {TrickleIceFragment.ContentType}.");

            TrickleIceFragment fragment;
            try
            {
                fragment = TrickleIceFragment.Parse(request.Body ?? string.Empty);
            }
            catch (FormatException ex)
            {
                return Error(400, ex.Message);
            }
            var restarted = await handler.TrickleAsync(request.Session, fragment, request.IfMatch, cancellationToken).ConfigureAwait(false);
            if (restarted == null)
                return new HttpSignalingResponse { StatusCode = 204 };

            // on an ICE restart, return the session's new credentials and candidates, and the ETag of its new ICE session
            var response = new HttpSignalingResponse { StatusCode = 200, ContentType = TrickleIceFragment.ContentType, Body = restarted.ToString() };
            if (restarted.Ufrag != null)
                response.Headers.Add(new KeyValuePair<string, string>("ETag", ETagOf(restarted.Ufrag)));
            return response;
        }

        /// <summary>The ETag of an ICE session (RFC 9725 4.3.1), made from the server's ICE ufrag: "\"&lt;ufrag&gt;\"".</summary>
        public static string ETagOf(string ufrag) => "\"" + ufrag + "\"";

        private static HttpSignalingResponse Error(int statusCode, string message)
            => new HttpSignalingResponse { StatusCode = statusCode, ContentType = "text/plain; charset=utf-8", Body = message };

        private static string IceUfrag(string sdp)
        {
            if (sdp == null)
                return null;
            foreach (string raw in sdp.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("a=ice-ufrag:", StringComparison.Ordinal))
                    return line.Substring("a=ice-ufrag:".Length).Trim();
            }
            return null;
        }

        /// <summary>Whether the offer has a non-rejected audio or video media description with one of the given directions.</summary>
        protected static bool HasMedia(SessionDescription offer, params string[] directions)
            => offer.Media.Any(m => m.Port != 0 && (m.Kind == "audio" || m.Kind == "video") && directions.Contains(m.GetDirection(offer)));
    }
}
