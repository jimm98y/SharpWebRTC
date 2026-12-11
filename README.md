# SharpWebRTC
A WebRTC peer connection written in C# for .NET Standard 2.0, .NET Framework 4.7.2, .NET 10 and .NET 11, with no native dependencies. It works on either side: as a client that answers an offer to receive audio and video, or as a server that makes its own offer to send them.

[![SharpWebRTC on NuGet](https://img.shields.io/nuget/v/SharpWebRTC.svg?style=flat-square&label=SharpWebRTC)](https://www.nuget.org/packages/SharpWebRTC)
[![SharpWHIP on NuGet](https://img.shields.io/nuget/v/SharpWHIP.svg?style=flat-square&label=SharpWHIP)](https://www.nuget.org/packages/SharpWHIP)

Built on:
1. [SharpICE](https://github.com/jimm98y/SharpICE) - ICE [RFC8445](https://www.rfc-editor.org/rfc/rfc8445) and STUN [RFC8489](https://www.rfc-editor.org/rfc/rfc8489)
1. [SharpDTLS](https://github.com/jimm98y/SharpDTLS) - DTLS 1.2 [RFC6347](https://www.rfc-editor.org/rfc/rfc6347) and DTLS 1.3 [RFC9147](https://www.rfc-editor.org/rfc/rfc9147)
1. [SharpSRTP](https://github.com/jimm98y/SharpSRTP) - DTLS-SRTP [RFC5764](https://www.rfc-editor.org/rfc/rfc5764) and SRTP/SRTCP [RFC3711](https://www.rfc-editor.org/rfc/rfc3711)
1. [SharpSCTP](https://github.com/jimm98y/SharpSCTP) - SCTP [RFC9260](https://www.rfc-editor.org/rfc/rfc9260) and data channels [RFC8831](https://www.rfc-editor.org/rfc/rfc8831), [RFC8832](https://www.rfc-editor.org/rfc/rfc8832)
1. [SharpRTP](https://github.com/jimm98y/SharpRealTimeStreaming) - RTP payload formats for the codecs, from SharpRealTimeStreaming
1. [SharpRTCP](https://github.com/jimm98y/SharpRealTimeStreaming) - RTCP packets [RFC3550](https://www.rfc-editor.org/rfc/rfc3550), from SharpRealTimeStreaming

Features:
1. SDP offer and answer [RFC8829](https://www.rfc-editor.org/rfc/rfc8829): offered media in an accepted format is received, the rest is rejected
1. One transport for all media: BUNDLE [RFC9143](https://www.rfc-editor.org/rfc/rfc9143) and rtcp-mux [RFC5761](https://www.rfc-editor.org/rfc/rfc5761)
1. Tracks in any direction (sendrecv, sendonly, recvonly) on either side. Tracks the answerer adds before the offer arrives are matched to the offer's media descriptions by kind and format, and get the direction both sides allow
1. Renegotiation started by either side [RFC8829](https://www.rfc-editor.org/rfc/rfc8829): tracks can be added, stopped or change direction, each media description keeps its position, and ICE and DTLS continue unchanged. `NegotiationNeeded` and `TrackAdded` events; an offer can be rolled back on glare, as perfect negotiation requires
1. Each RTP packet is routed to its track by its SSRC once known, by the MID header extension [RFC8285](https://www.rfc-editor.org/rfc/rfc8285), by the sources signalled in the offer [RFC5576](https://www.rfc-editor.org/rfc/rfc5576), or by a payload type that only one track uses (browsers share payload types across tracks)
1. ICE as the offer requires: controlled role when the offerer is ICE lite, an ICE lite answerer when its options say so ("a=ice-lite"), end-of-candidates in the offer or trickled [RFC8838](https://www.rfc-editor.org/rfc/rfc8838), TCP candidates [RFC6544](https://www.rfc-editor.org/rfc/rfc6544) and mDNS candidate names
1. ICE restart [RFC8445](https://www.rfc-editor.org/rfc/rfc8445): a new offer with new ICE credentials is answered with new credentials from the agent, while the media and the DTLS association stay as they are
1. DTLS as client or server [RFC8842](https://www.rfc-editor.org/rfc/rfc8842), with the peer's certificate checked against the fingerprint in the SDP [RFC8122](https://www.rfc-editor.org/rfc/rfc8122)
1. DTLS, RTP and RTCP demultiplexed on the ICE transport [RFC7983](https://www.rfc-editor.org/rfc/rfc7983), and SRTP decrypted
1. Receiver reports [RFC3550](https://www.rfc-editor.org/rfc/rfc3550) sent back to the sender, and Picture Loss Indications [RFC4585](https://www.rfc-editor.org/rfc/rfc4585) on request

As a server that sends media:
1. Send-only tracks offered in the given formats, each with its own SSRC: "a=ssrc" and "a=msid" [RFC8830](https://www.rfc-editor.org/rfc/rfc8830), plus "nack", "nack pli" and "ccm fir" for video. The offer includes all local candidates and DTLS "actpass"
1. The formats chosen in the answer are used, and tracks the answer rejects are reported; DTLS takes the role the answer leaves
1. RTP packets built from the given payloads: the header is written and the packet is protected with SRTP in a pooled buffer
1. Sender reports [RFC3550](https://www.rfc-editor.org/rfc/rfc3550) for each track, the receiver's report blocks read, and a BYE on close
1. NACKs [RFC4585](https://www.rfc-editor.org/rfc/rfc4585) answered by resending recently sent packets unchanged; Picture Loss Indications and Full Intra Requests [RFC5104](https://www.rfc-editor.org/rfc/rfc5104) raised as key frame requests

On either side:
1. Data channels over SCTP in DTLS [RFC8261](https://www.rfc-editor.org/rfc/rfc8261): `CreateDataChannel` and `DataChannelReceived`, with "a=sctp-port" or the older drafts' "a=sctpmap"
1. Header extensions [RFC8285](https://www.rfc-editor.org/rfc/rfc8285) with the negotiated IDs: MID, transport-wide sequence numbers and abs-send-time written on sent packets; RIDs [RFC8852](https://www.rfc-editor.org/rfc/rfc8852), audio level [RFC6464](https://www.rfc-editor.org/rfc/rfc6464) and video orientation read from received packets; "a=extmap-allow-mixed"
1. Congestion control: transport-wide feedback sent for received packets. The peer's feedback on sent packets drives a bandwidth estimate [draft-ietf-rmcat-gcc-02](https://datatracker.ietf.org/doc/html/draft-ietf-rmcat-gcc-02), based on the delay trend and packet loss and capped at the peer's REMB. `EstimatedBitrate` and `BitrateEstimateChanged` expose it, and video is paced at 2.5 times the estimate
1. Loss recovery: NACKs for gaps in received packets; RTX [RFC4588](https://www.rfc-editor.org/rfc/rfc4588) in both directions; RED [RFC2198](https://www.rfc-editor.org/rfc/rfc2198) and ULPFEC [RFC5109](https://www.rfc-editor.org/rfc/rfc5109) received, and RED redundancy sent for audio. With `ReorderDelay` set, packets from each source are delivered in order
1. Simulcast [RFC8853](https://www.rfc-editor.org/rfc/rfc8853) in both directions: the RID layers a peer sends are received, each on its own SSRC; a track with RIDs sends all its layers, or only the first to a peer without simulcast
1. `GetStats`: the transport, each received source, each sending track (including the peer's reports on it and the round-trip time), and each data channel
1. No allocations per packet when sending, receiving, recovering losses or exchanging feedback

Tested with Chrome, Edge and Firefox (with OpenH264). They receive its H.264 and PCMU, and lost packets are recovered through NACKs.

`src/SharpWebRTC.BrowserCheck` runs automated checks against the same browsers. It serves a page that negotiates with a PeerConnection over a WebSocket using perfect negotiation, with the browser as the impolite peer. The checks cover two videos sharing one payload type, a track added mid-call that decodes the browser's video and sends it back, a video stopped by the browser, glare, data channels opened by either side, congestion control in both directions, NACK and RTX loss recovery in both directions with in-order delivery, FEC, simulcast in both directions, and a comparison of the stats on both sides. Each browser runs headless with its own profile, and exit code 0 means every check passed:
```
dotnet run --project src/SharpWebRTC.BrowserCheck -- edge|chrome|firefox
dotnet run --project src/SharpWebRTC.BrowserCheck -- none    # prints the page's address, to open in any browser
```

A client that receives:
```cs
var connection = new PeerConnection();
connection.RtpPacketReceived += (s, e) => { /* e.Track, e.Format, and the RTP packet in e.Buffer, e.Offset, e.Count */ };
connection.RtcpPacketReceived += (s, e) => { /* e.SenderReports */ };
string answer = await connection.CreateAnswerAsync(offer);
// send the answer to the offerer, then add the offerer's trickled candidates, ending with the empty one:
connection.AddRemoteCandidate(candidate);
// when the offerer restarts ICE, answer its new offer with new credentials:
string again = await connection.CreateAnswerAsync(newOffer);
```

A server that sends:
```cs
var connection = new PeerConnection();
var video = connection.AddTrack("video", new RtpFormat { PayloadType = 102, Name = "H264", ClockRate = 90000, Parameters = "packetization-mode=1;profile-level-id=42e01f" });
var audio = connection.AddTrack("audio", new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 });
connection.KeyFrameRequested += (s, track) => { /* send a key frame on this track next */ };
string offer = await connection.CreateOfferAsync();
// send the offer to the peer, then set its answer and add its trickled candidates:
connection.SetAnswer(answer);
connection.AddRemoteCandidate(candidate);
// once connected, send each payload with its RTP timestamp, marker bit and payload type:
connection.SendRtp(video, payload, timestamp, marker, 102);
```

To work with whole encoded frames instead of payloads, `SendFrame` splits each frame into packets and `FrameReceived` reassembles them, using SharpRTP's packetizers and depacketizers: H.264, H.265 and H.266 in Annex B, AV1, VP9, VP8, Opus, G.711, G.722, and the other payload formats SharpRTP supports. `PeerConnectionOptions.Packetizers` and `Depacketizers` map encoding names to them; to add a codec or replace a built-in one, register your own `IRTPPacketizer` or `IRTPDepacketizer`:
```cs
connection.SendFrame(video, accessUnit, timestamp, 102);
connection.FrameReceived += (s, e) => { /* a complete frame in e.Buffer, e.Offset, e.Count; for VP8, VP9 and AV1, starting at the first key frame */ };
```

## WHIP and WHEP
SharpWHIP implements the HTTP signalling for WHIP (RFC 9725, publishing) and WHEP (playback): the offer is POSTed as `application/sdp`, the 201 response carries the answer and the session's `Location`, candidates are PATCHed as `application/trickle-ice-sdpfrag`, and the session is DELETEd at the end.

A client that plays a stream:
```cs
using var whep = new WhepClient(new Uri("https://server/whep/camera1"));
var connection = new PeerConnection();
connection.AddTrack("video", MediaDirection.RecvOnly, new RtpFormat { PayloadType = 102, Name = "H264", ClockRate = 90000, Parameters = "packetization-mode=1;profile-level-id=42e01f" });
await whep.ConnectAsync(connection);
// if the network path fails: both sides get new ICE credentials, PATCHed with If-Match "*", and the session and its DTLS are kept
await whep.RestartIceAsync(connection);
// ...
await whep.DisconnectAsync();
```

An endpoint works with any HTTP server. The server routes the endpoint's URL to `Resource` and each session's URL to `Session`, and sends back the response that `HandleAsync` returns. An `IHttpSignalingHandler` creates the sessions by calling `CreateAnswerAsync` with the offer. When a client restarts ICE, the handler applies the new credentials to the client's previous offer (`TrickleIceFragment.ApplyTo`) and answers it:
```cs
var endpoint = new WhepEndpoint();
var response = await endpoint.HandleAsync(new HttpSignalingRequest { Method = "POST", ContentType = contentType, Body = body, Resource = "camera1" }, handler);
```

## Samples
The [samples](src/Samples/README.md) folder has a WPF app for each scenario in [webrtc.github.io/samples](https://webrtc.github.io/samples/).
