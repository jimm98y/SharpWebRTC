# SharpWebRTC
A WebRTC peer connection written in C#, netstandard2.0 and NET10 without any native dependencies, of either side: a client that answers an offer to receive its audio and video, or a server that offers its own to send them.

Built of:
1. [SharpICE](https://github.com/jimm98y/SharpICE) - ICE [RFC8445](https://www.rfc-editor.org/rfc/rfc8445) and STUN [RFC8489](https://www.rfc-editor.org/rfc/rfc8489)
1. [SharpSRTP](https://github.com/jimm98y/SharpSRTP) - DTLS-SRTP [RFC5764](https://www.rfc-editor.org/rfc/rfc5764) and SRTP/SRTCP [RFC3711](https://www.rfc-editor.org/rfc/rfc3711)

What it does:
1. SDP offer and answer [RFC8829](https://www.rfc-editor.org/rfc/rfc8829): the media the offer sends, of the formats accepted, received; the rest rejected
1. One transport for all media: BUNDLE [RFC9143](https://www.rfc-editor.org/rfc/rfc9143) and rtcp-mux [RFC5761](https://www.rfc-editor.org/rfc/rfc5761)
1. Tracks of either direction - sendrecv, sendonly, recvonly - of either side: an answerer's tracks added before the offer take its media descriptions of their kind and formats, of the direction left of both
1. Offers and answers after the first, of either side [RFC8829](https://www.rfc-editor.org/rfc/rfc8829): tracks added, stopped, or of another direction, each media description in its place, ICE and DTLS as they were; NegotiationNeeded and TrackAdded; an offer rolled back, of glare, as perfect negotiation has it
1. Each RTP packet of its track: of its source bound, of its MID header extension [RFC8285](https://www.rfc-editor.org/rfc/rfc8285), of the sources the offer signals [RFC5576](https://www.rfc-editor.org/rfc/rfc5576), or of a payload type of one track alone, as browsers share them across tracks
1. ICE of the offer's: an offerer of ICE lite controlled, a lite answerer of its options saying "a=ice-lite", end-of-candidates of the offer or trickled [RFC8838](https://www.rfc-editor.org/rfc/rfc8838), candidates of TCP [RFC6544](https://www.rfc-editor.org/rfc/rfc6544) and of mDNS names
1. ICE restart [RFC8445](https://www.rfc-editor.org/rfc/rfc8445): a new offer of new ICE credentials answered of the agent's new ones, the media and the DTLS association as they were
1. DTLS as the client or the server [RFC8842](https://www.rfc-editor.org/rfc/rfc8842), the peer's certificate checked against the offer's fingerprint [RFC8122](https://www.rfc-editor.org/rfc/rfc8122)
1. DTLS, RTP and RTCP told apart on the ICE transport [RFC7983](https://www.rfc-editor.org/rfc/rfc7983), their SRTP undone
1. Receiver reports [RFC3550](https://www.rfc-editor.org/rfc/rfc3550) back to the sender, and Picture Loss Indications [RFC4585](https://www.rfc-editor.org/rfc/rfc4585) on request

And of a server, that sends:
1. Send-only tracks offered, of the formats given, each of its own source: "a=ssrc" and "a=msid" [RFC8830](https://www.rfc-editor.org/rfc/rfc8830), "nack", "nack pli" and "ccm fir" of video; the offer of all its candidates, DTLS "actpass"
1. The answer's formats taken, the tracks it rejects told of; DTLS as the role the answer leaves
1. RTP of the payloads given: its header written, protected by SRTP in a buffer of a pool
1. Sender reports [RFC3550](https://www.rfc-editor.org/rfc/rfc3550) of each track, the receiver's report blocks read, and a BYE as it closes
1. NACKs [RFC4585](https://www.rfc-editor.org/rfc/rfc4585) answered of the packets last sent, as they went; Picture Loss Indications and Full Intra Requests [RFC5104](https://www.rfc-editor.org/rfc/rfc5104) told of as a key frame requested

Tried against Chrome, Edge and Firefox (of OpenH264), which receive its H.264 and PCMU, and recover what is lost of its NACKs.

Checked against them too, of `src/SharpWebRTC.BrowserCheck`: a page that negotiates with a PeerConnection over a WebSocket, of perfect negotiation - the browser impolite - two videos of one payload type, a track added mid-call that sends the browser's video back, decoded, a video the browser stops, and glare. Each browser headless, of a profile of its own; the exit code 0 of all passed:
```
dotnet run --project src/SharpWebRTC.BrowserCheck -- edge|chrome|firefox
dotnet run --project src/SharpWebRTC.BrowserCheck -- none    # the page's address, for a browser of one's own
```

A client, that receives:
```cs
var connection = new PeerConnection();
connection.RtpPacketReceived += (s, e) => { /* e.Track, e.Format, the RTP packet of e.Buffer, e.Offset, e.Count */ };
connection.RtcpPacketReceived += (s, e) => { /* e.SenderReports */ };
string answer = await connection.CreateAnswerAsync(offer);
// the answer to the offerer; the offerer's trickled candidates, and its last, empty one:
connection.AddRemoteCandidate(candidate);
// a new offer of the offerer's ICE restart: the answer of the new credentials
string again = await connection.CreateAnswerAsync(newOffer);
```

A server, that sends:
```cs
var connection = new PeerConnection();
var video = connection.AddTrack("video", new RtpFormat { PayloadType = 102, Name = "H264", ClockRate = 90000, Parameters = "packetization-mode=1;profile-level-id=42e01f" });
var audio = connection.AddTrack("audio", new RtpFormat { PayloadType = 111, Name = "opus", ClockRate = 48000, Channels = 2 });
connection.KeyFrameRequested += (s, track) => { /* a key frame of the track next */ };
string offer = await connection.CreateOfferAsync();
// the offer to the peer; its answer, and its trickled candidates:
connection.SetAnswer(answer);
connection.AddRemoteCandidate(candidate);
// once connected, each payload of its RTP timestamp, its marker and its payload type
connection.SendRtp(video, payload, timestamp, marker, 102);
```
