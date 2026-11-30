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
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWHIP
{
    /// <summary>
    /// A request to a WHIP or WHEP endpoint or session, of whatever HTTP server took it: the server routes it - the endpoint's
    /// URL to <see cref="Resource"/>, a session's URL to <see cref="Session"/> - and hands it to
    /// <see cref="HttpSignalingEndpoint.HandleAsync"/>.
    /// </summary>
    public sealed class HttpSignalingRequest
    {
        /// <summary>"POST", "PATCH", "DELETE" or "OPTIONS".</summary>
        public string Method { get; set; }

        /// <summary>The request's Content-Type, parameters and all.</summary>
        public string ContentType { get; set; }

        /// <summary>The request's body: of POST the offer, of PATCH a <see cref="TrickleIceFragment"/>.</summary>
        public string Body { get; set; }

        /// <summary>The request's If-Match: of a PATCH, the session's ETag of its candidates, or "*" of an ICE restart.</summary>
        public string IfMatch { get; set; }

        /// <summary>Of a request to the endpoint, what it publishes or plays: a stream's name, of the server's routing.</summary>
        public string Resource { get; set; }

        /// <summary>Of a request to a session's URL, the session, as the server's routing takes it of the URL; else null.</summary>
        public string Session { get; set; }
    }

    /// <summary>The response to an <see cref="HttpSignalingRequest"/>, for the HTTP server to send.</summary>
    public sealed class HttpSignalingResponse
    {
        public int StatusCode { get; set; }

        /// <summary>Of a body, its Content-Type; else null.</summary>
        public string ContentType { get; set; }

        /// <summary>The body, or null.</summary>
        public string Body { get; set; }

        /// <summary>The headers besides Content-Type, in order: a name may be given more than once, as Link is.</summary>
        public List<KeyValuePair<string, string>> Headers { get; } = new List<KeyValuePair<string, string>>();
    }

    /// <summary>
    /// A session the <see cref="IHttpSignalingHandler"/> made of an offer: its URL - the Location of the response, which the
    /// client resolves of the endpoint's URL, so it may be relative - and its answer.
    /// </summary>
    public sealed class HttpSignalingSession
    {
        public string Location { get; set; }
        public string Answer { get; set; }
    }

    /// <summary>
    /// An HTTP error of signalling: of a handler, the response the endpoint gives - 404 of a session it does not know, 503
    /// of no room, and so on; of a client, the response it had.
    /// </summary>
    public class HttpSignalingException : Exception
    {
        public HttpSignalingException(int statusCode, string message, TimeSpan? retryAfter = null) : base(message)
        {
            StatusCode = statusCode;
            RetryAfter = retryAfter;
        }

        public int StatusCode { get; }

        /// <summary>Of a response of Retry-After, how long to wait.</summary>
        public TimeSpan? RetryAfter { get; }
    }

    /// <summary>
    /// The sessions of a WHIP or WHEP endpoint: of an offer, a session and its answer, its candidates trickled of PATCH, and
    /// its end of DELETE. Each throws an <see cref="HttpSignalingException"/> of the response it gives instead - of a session
    /// it does not know, 404.
    /// </summary>
    public interface IHttpSignalingHandler
    {
        /// <summary>A session of the offer, for the resource the endpoint's URL names.</summary>
        Task<HttpSignalingSession> CreateSessionAsync(string resource, string offer, CancellationToken cancellationToken);

        /// <summary>
        /// The candidates the client trickles of a session: null, of a 204. Of an ICE restart - credentials other than its
        /// offer's, of the If-Match "*" (RFC 9725 4.3.2) - the session's new credentials and candidates, of a 200: of the
        /// client's previous offer of the fragment's (<see cref="TrickleIceFragment.ApplyTo"/>), the answer to it, as a
        /// fragment (<see cref="TrickleIceFragment.Parse"/>). Of a restart it does not do, an
        /// <see cref="HttpSignalingException"/> of 422; of a fragment of the credentials of before a restart, of 412.
        /// </summary>
        /// <param name="ifMatch">The request's If-Match: the session's ETag, "*" of a restart, or null of none.</param>
        Task<TrickleIceFragment> TrickleAsync(string session, TrickleIceFragment fragment, string ifMatch, CancellationToken cancellationToken);

        /// <summary>Ends a session.</summary>
        Task DeleteSessionAsync(string session, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The Link headers of ICE servers (RFC 9725 4.6): of each STUN and TURN server, "&lt;uri&gt;; rel="ice-server"", of a
    /// TURN server's credentials, "; username=...; credential=...; credential-type="password"".
    /// </summary>
    public static class IceServerLinks
    {
        public static IEnumerable<string> Format(IEnumerable<string> stunServers, IEnumerable<IceTurnServer> turnServers)
        {
            if (stunServers != null)
            {
                foreach (string stun in stunServers)
                {
                    if (!string.IsNullOrWhiteSpace(stun))
                        yield return $"<{(stun.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) || stun.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase) ? stun : "stun:" + stun)}>; rel=\"ice-server\"";
                }
            }
            if (turnServers != null)
            {
                foreach (var turn in turnServers)
                {
                    if (turn == null || string.IsNullOrWhiteSpace(turn.Uri))
                        continue;
                    var link = new StringBuilder().Append('<').Append(turn.Uri).Append(">; rel=\"ice-server\"");
                    if (turn.Username != null)
                        link.Append("; username=").Append(Quote(turn.Username));
                    if (turn.Password != null)
                        link.Append("; credential=").Append(Quote(turn.Password)).Append("; credential-type=\"password\"");
                    yield return link.ToString();
                }
            }
        }

        /// <summary>
        /// The ICE servers of Link headers' values - each of one or more links, separated by commas - of rel="ice-server"
        /// alone: of "stun:" and "stuns:", a STUN server; of "turn:" and "turns:", a TURN server of its credentials.
        /// </summary>
        public static void Parse(IEnumerable<string> links, List<string> stunServers, List<IceTurnServer> turnServers)
        {
            if (links == null)
                return;
            foreach (string header in links)
            {
                foreach (string link in SplitLinks(header ?? string.Empty))
                {
                    int open = link.IndexOf('<');
                    int close = open < 0 ? -1 : link.IndexOf('>', open + 1);
                    if (close < 0)
                        continue;
                    string uri = link.Substring(open + 1, close - open - 1).Trim();
                    var parameters = Parameters(link.Substring(close + 1));
                    if (!parameters.TryGetValue("rel", out string rel) || !string.Equals(rel, "ice-server", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (uri.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase))
                    {
                        stunServers?.Add(uri);
                    }
                    else if (uri.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("turns:", StringComparison.OrdinalIgnoreCase))
                    {
                        parameters.TryGetValue("username", out string username);
                        parameters.TryGetValue("credential", out string credential);
                        turnServers?.Add(new IceTurnServer { Uri = uri, Username = username, Password = credential });
                    }
                }
            }
        }

        private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // the links of a header's value, at the commas outside "<...>" and quotes
        private static IEnumerable<string> SplitLinks(string header)
        {
            int start = 0;
            bool quoted = false, inUri = false;
            for (int i = 0; i < header.Length; i++)
            {
                char c = header[i];
                if (quoted)
                {
                    if (c == '\\')
                        i++;
                    else if (c == '"')
                        quoted = false;
                }
                else if (inUri)
                {
                    if (c == '>')
                        inUri = false;
                }
                else if (c == '"')
                    quoted = true;
                else if (c == '<')
                    inUri = true;
                else if (c == ',')
                {
                    yield return header.Substring(start, i - start);
                    start = i + 1;
                }
            }
            if (start < header.Length)
                yield return header.Substring(start);
        }

        // "; name=value; name="value"" of the parameters of a link, the names in lower case
        private static Dictionary<string, string> Parameters(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && (text[i] == ';' || char.IsWhiteSpace(text[i])))
                    i++;
                int nameStart = i;
                while (i < text.Length && text[i] != '=' && text[i] != ';')
                    i++;
                string name = text.Substring(nameStart, i - nameStart).Trim();
                string value = string.Empty;
                if (i < text.Length && text[i] == '=')
                {
                    i++;
                    while (i < text.Length && char.IsWhiteSpace(text[i]))
                        i++;
                    if (i < text.Length && text[i] == '"')
                    {
                        var quoted = new StringBuilder();
                        for (i++; i < text.Length && text[i] != '"'; i++)
                        {
                            if (text[i] == '\\' && i + 1 < text.Length)
                                i++;
                            quoted.Append(text[i]);
                        }
                        i++;
                        value = quoted.ToString();
                    }
                    else
                    {
                        int valueStart = i;
                        while (i < text.Length && text[i] != ';')
                            i++;
                        value = text.Substring(valueStart, i - valueStart).Trim();
                    }
                }
                if (name.Length > 0 && !result.ContainsKey(name))
                    result[name] = value;
            }
            return result;
        }
    }

    internal static class MediaTypes
    {
        public const string Sdp = "application/sdp";

        // of a Content-Type, whether it is the media type, of any parameters
        public static bool Is(string contentType, string mediaType)
        {
            if (contentType == null)
                return false;
            int semicolon = contentType.IndexOf(';');
            string type = (semicolon < 0 ? contentType : contentType.Substring(0, semicolon)).Trim();
            return string.Equals(type, mediaType, StringComparison.OrdinalIgnoreCase);
        }

        public static string Seconds(TimeSpan delay) => Math.Max(0, (int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
    }
}
