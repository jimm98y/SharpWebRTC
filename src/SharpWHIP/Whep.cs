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
    /// The client of a WHEP endpoint (draft-ietf-wish-whep), of the media it plays: tracks that receive - of
    /// <see cref="SharpWebRTC.MediaDirection.RecvOnly"/> - added to the peer connection
    /// <see cref="HttpSignalingClient.ConnectAsync"/> offers of. Its signalling is WHIP's (<see cref="HttpSignalingClient"/>).
    /// </summary>
    public sealed class WhepClient : HttpSignalingClient
    {
        /// <param name="endpoint">The WHEP endpoint's URL.</param>
        /// <param name="httpClient">Of none, one of its own, disposed of it.</param>
        public WhepClient(Uri endpoint, HttpClient httpClient = null) : base(endpoint, httpClient)
        {
        }
    }

    /// <summary>
    /// A WHEP endpoint (draft-ietf-wish-whep) of any HTTP server: of an offer that receives - audio or video, "recvonly" or
    /// "sendrecv" - a session of its <see cref="IHttpSignalingHandler"/>, which sends it the stream it plays. Its HTTP is
    /// WHIP's (<see cref="HttpSignalingEndpoint"/>).
    /// </summary>
    public sealed class WhepEndpoint : HttpSignalingEndpoint
    {
        protected override string CheckOffer(SessionDescription offer)
            => HasMedia(offer, "recvonly", "sendrecv") ? null : "A WHEP offer is to receive audio or video: it receives none.";
    }
}
