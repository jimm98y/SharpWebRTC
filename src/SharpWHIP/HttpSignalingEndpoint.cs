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
    /// The HTTP of a WHIP or WHEP endpoint and its sessions, of any HTTP server: the server routes a request - of the
    /// endpoint's URL, its resource; of a session's URL, the session - and sends the response this gives. Of POST to the
    /// endpoint, an offer of "application/sdp": 201 of the session's answer and its Location. Of PATCH to a session, a
    /// fragment of trickle ICE: 204. Of DELETE, 200. Of OPTIONS, 204 of what it accepts; of any other method, 405. CORS and
    /// authentication are the server's.
    /// </summary>
    public abstract class HttpSignalingEndpoint
    {
        /// <summary>The STUN servers told of in the Link headers of a session made (RFC 9725 4.6), "stun:host:port".</summary>
        public List<string> StunServers { get; } = new List<string>();

        /// <summary>The TURN servers told of in the Link headers of a session made, of their credentials.</summary>
        public List<IceTurnServer> TurnServers { get; } = new List<IceTurnServer>();

        /// <summary>
        /// Of each response that tells of ICE servers, TURN servers of credentials made for it - of a TURN server of short-lived
        /// ones (<c>SharpTURN.TurnRestCredentials</c>) - told of after <see cref="TurnServers"/>; of null, none.
        /// </summary>
        public Func<IEnumerable<IceTurnServer>> TurnServersOf { get; set; }

        // the Link headers of the ICE servers: of a 201, and of the endpoint's OPTIONS, that a client knows them before it
        //  gathers its candidates of the offer it is to send
        private void AddIceServerLinks(HttpSignalingResponse response)
        {
            var turnServers = TurnServersOf != null ? TurnServers.Concat(TurnServersOf() ?? Enumerable.Empty<IceTurnServer>()) : TurnServers;
            foreach (string link in IceServerLinks.Format(StunServers, turnServers))
                response.Headers.Add(new KeyValuePair<string, string>("Link", link));
        }

        /// <summary>
        /// Of an offer, why it is not one this endpoint takes - of WHIP, one that sends nothing; of WHEP, one that receives
        /// nothing - or null of one it takes.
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
            // the ICE session of the answer (RFC 9725 4.3.1): of its credentials, which an ICE restart changes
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

            // of an ICE restart, the session's new credentials and candidates, and the ETag of its new ICE session
            var response = new HttpSignalingResponse { StatusCode = 200, ContentType = TrickleIceFragment.ContentType, Body = restarted.ToString() };
            if (restarted.Ufrag != null)
                response.Headers.Add(new KeyValuePair<string, string>("ETag", ETagOf(restarted.Ufrag)));
            return response;
        }

        /// <summary>The ETag of an ICE session (RFC 9725 4.3.1), of the server's ICE ufrag: "\"&lt;ufrag&gt;\"".</summary>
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

        /// <summary>Whether a media description, not rejected, of audio or video, is of one of the directions.</summary>
        protected static bool HasMedia(SessionDescription offer, params string[] directions)
            => offer.Media.Any(m => m.Port != 0 && (m.Kind == "audio" || m.Kind == "video") && directions.Contains(m.GetDirection(offer)));
    }
}
