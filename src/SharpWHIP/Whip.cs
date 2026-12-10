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

using SharpWebRTC.SDP;
using System;
using System.Net.Http;

namespace SharpWHIP
{
    /// <summary>
    /// A client for a WHIP endpoint (RFC 9725), for the media it publishes: add sending tracks to the peer connection that
    /// <see cref="HttpSignalingClient.ConnectAsync"/> offers from.
    /// </summary>
    public sealed class WhipClient : HttpSignalingClient
    {
        /// <param name="endpoint">The WHIP endpoint's URL.</param>
        /// <param name="httpClient">If null, the client creates its own and disposes of it.</param>
        public WhipClient(Uri endpoint, HttpClient httpClient = null) : base(endpoint, httpClient)
        {
        }
    }

    /// <summary>
    /// A WHIP endpoint (RFC 9725) for any HTTP server: for an offer that sends audio or video ("sendonly" or "sendrecv"),
    /// its <see cref="IHttpSignalingHandler"/> creates a session that receives what the client publishes.
    /// </summary>
    public sealed class WhipEndpoint : HttpSignalingEndpoint
    {
        protected override string CheckOffer(SessionDescription offer)
            => HasMedia(offer, "sendonly", "sendrecv") ? null : "A WHIP offer is to send audio or video: it sends none.";
    }
}
