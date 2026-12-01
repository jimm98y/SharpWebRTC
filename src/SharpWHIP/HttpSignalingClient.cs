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
using SharpWebRTC;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWHIP
{
    /// <summary>
    /// The client of a WHIP or WHEP endpoint: its offer POSTed to the endpoint's URL, the session's URL and answer of the
    /// response; candidates trickled of PATCH, and the session ended of DELETE. Of each response that is not a success, an
    /// <see cref="HttpSignalingException"/>.
    /// </summary>
    public abstract class HttpSignalingClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;

        /// <param name="endpoint">The endpoint's URL.</param>
        /// <param name="httpClient">Of none, one of its own, disposed of it.</param>
        protected HttpSignalingClient(Uri endpoint, HttpClient httpClient = null)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _ownsHttp = httpClient == null;
            _http = httpClient ?? new HttpClient();
        }

        public Uri Endpoint { get; }

        /// <summary>Of a token, sent of each request as "Authorization: Bearer &lt;token&gt;" (RFC 9725 4.5).</summary>
        public string BearerToken { get; set; }

        /// <summary>
        /// Of no <see cref="BearerToken"/>, the Authorization of each request of another scheme: of a server of HTTP Basic
        /// authentication, "Basic" of the user and password.
        /// </summary>
        public AuthenticationHeaderValue Authorization { get; set; }

        /// <summary>
        /// The session's URL, of the response to the offer; null before it, and after <see cref="DisconnectAsync"/>. Null too
        /// of a server whose 201 has no Location, as go2rtc's: its answer is taken, but its session can be neither trickled to,
        /// restarted nor ended.
        /// </summary>
        public Uri SessionUrl { get; private set; }

        /// <summary>The ETag of the response to the offer, sent as If-Match of each PATCH; null of none.</summary>
        public string ETag { get; private set; }

        /// <summary>The STUN servers the endpoint told of in its Link headers, "stun:host:port".</summary>
        public List<string> StunServers { get; } = new List<string>();

        /// <summary>The TURN servers the endpoint told of in its Link headers, of their credentials.</summary>
        public List<IceTurnServer> TurnServers { get; } = new List<IceTurnServer>();

        /// <summary>POSTs the offer to the endpoint: the session's URL kept, and its answer returned.</summary>
        public async Task<string> SendOfferAsync(string offer, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(offer))
                throw new ArgumentException("The offer is empty.", nameof(offer));
            if (SessionUrl != null)
                throw new InvalidOperationException("It has a session already: of another, DisconnectAsync first.");

            using (var request = Request(HttpMethod.Post, Endpoint, offer, MediaTypes.Sdp))
            using (var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
            {
                string body = await ReadAsync(response).ConfigureAwait(false);
                if ((int)response.StatusCode != 201 && (int)response.StatusCode != 200)
                    throw Error(response, body);
                // RFC 9725 4.2 has a Location of every session; of a server that gives none, its answer still plays
                var location = response.Headers.Location;
                SessionUrl = location == null ? null : location.IsAbsoluteUri ? location : new Uri(response.RequestMessage?.RequestUri ?? Endpoint, location);
                ETag = response.Headers.ETag?.ToString();
                StunServers.Clear();
                TurnServers.Clear();
                if (response.Headers.TryGetValues("Link", out IEnumerable<string> links))
                    IceServerLinks.Parse(links, StunServers, TurnServers);
                return body;
            }
        }

        /// <summary>
        /// Offers of the peer connection - of the tracks added to it, its candidates in the offer - and sets the endpoint's
        /// answer. Of a failure of the answer, the session is ended.
        /// </summary>
        public async Task ConnectAsync(PeerConnection peerConnection, CancellationToken cancellationToken = default)
        {
            if (peerConnection == null)
                throw new ArgumentNullException(nameof(peerConnection));
            string offer = await peerConnection.CreateOfferAsync(cancellationToken).ConfigureAwait(false);
            string answer = await SendOfferAsync(offer, cancellationToken).ConfigureAwait(false);
            try
            {
                peerConnection.SetAnswer(answer);
            }
            catch
            {
                try
                {
                    await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // the session times out of itself; the answer's failure is what is told
                }
                throw;
            }
        }

        /// <summary>PATCHes candidates to the session, of If-Match of its ETag.</summary>
        public Task TrickleAsync(TrickleIceFragment fragment, CancellationToken cancellationToken = default)
            => PatchAsync(fragment, ETag, cancellationToken);

        /// <summary>
        /// Restarts ICE of the session (RFC 9725 4.3.2): PATCHes the fragment of the client's new credentials - and of any
        /// candidates of them - of If-Match "*", and returns the session's new credentials and candidates, its ETag kept.
        /// </summary>
        /// <exception cref="HttpSignalingException">Of a session that does not restart, 422; of a response of no fragment, its status.</exception>
        public async Task<TrickleIceFragment> RestartIceAsync(TrickleIceFragment fragment, CancellationToken cancellationToken = default)
        {
            var restarted = await PatchAsync(fragment, "*", cancellationToken).ConfigureAwait(false);
            return restarted ?? throw new HttpSignalingException(204, "The ICE restart was answered of no credentials.");
        }

        /// <summary>
        /// Restarts ICE of the peer connection and of the session: its agent restarted, an offer of its new credentials and
        /// candidates, of which <see cref="RestartIceAsync(TrickleIceFragment, CancellationToken)"/>; the session's answer
        /// its previous one of the session's new credentials and candidates. Its DTLS association and media are kept.
        /// </summary>
        public async Task RestartIceAsync(PeerConnection peerConnection, CancellationToken cancellationToken = default)
        {
            if (peerConnection == null)
                throw new ArgumentNullException(nameof(peerConnection));
            var previous = peerConnection.RemoteDescription ?? throw new InvalidOperationException("The peer connection has no answer: ConnectAsync first.");
            peerConnection.IceAgent.Restart();
            string offer = await peerConnection.CreateOfferAsync(cancellationToken).ConfigureAwait(false);
            var restarted = await RestartIceAsync(TrickleIceFragment.Parse(offer), cancellationToken).ConfigureAwait(false);
            peerConnection.SetAnswer(restarted.ApplyTo(previous.ToString()));
        }

        // a PATCH of the fragment: of a 204, null; of a 200, the session's fragment of its body, and its ETag of an ICE restart
        private async Task<TrickleIceFragment> PatchAsync(TrickleIceFragment fragment, string ifMatch, CancellationToken cancellationToken)
        {
            if (fragment == null)
                throw new ArgumentNullException(nameof(fragment));
            var session = SessionUrl ?? throw new InvalidOperationException("It has no session: SendOfferAsync first.");
            using (var request = Request(new HttpMethod("PATCH"), session, fragment.ToString(), TrickleIceFragment.ContentType))
            {
                if (ifMatch != null)
                    request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
                using (var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    string body = await ReadAsync(response).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw Error(response, body);
                    if ((int)response.StatusCode != 200 || string.IsNullOrWhiteSpace(body))
                        return null;
                    if (response.Headers.ETag != null)
                        ETag = response.Headers.ETag.ToString();
                    return TrickleIceFragment.Parse(body);
                }
            }
        }

        /// <summary>DELETEs the session; of none, nothing. Of a session the endpoint no longer knows (404), done as well.</summary>
        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            var session = SessionUrl;
            if (session == null)
                return;
            SessionUrl = null;
            ETag = null;
            using (var request = Request(HttpMethod.Delete, session, null, null))
            using (var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode && (int)response.StatusCode != 404)
                    throw Error(response, await ReadAsync(response).ConfigureAwait(false));
            }
        }

        public void Dispose()
        {
            if (_ownsHttp)
                _http.Dispose();
        }

        private HttpRequestMessage Request(HttpMethod method, Uri uri, string body, string contentType)
        {
            var request = new HttpRequestMessage(method, uri);
            if (body != null)
            {
                request.Content = new StringContent(body, new UTF8Encoding(false));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            }
            if (BearerToken != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
            else if (Authorization != null)
                request.Headers.Authorization = Authorization;
            return request;
        }

        // of .NET Framework, a response of no body - a 204 - has no Content
        private static async Task<string> ReadAsync(HttpResponseMessage response)
            => response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        private static HttpSignalingException Error(HttpResponseMessage response, string body)
        {
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is DateTimeOffset date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
            string message = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body.Trim();
            return new HttpSignalingException((int)response.StatusCode, $"{(int)response.StatusCode} {message}", retryAfter);
        }
    }
}
