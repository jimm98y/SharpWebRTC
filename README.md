# SharpWebRTC
A WebRTC peer connection written in C#, netstandard2.0 and NET10 without any native dependencies: it answers an offer to receive its audio and video.

Built of:
1. [SharpICE](https://github.com/jimm98y/SharpICE) - ICE [RFC8445](https://www.rfc-editor.org/rfc/rfc8445) and STUN [RFC8489](https://www.rfc-editor.org/rfc/rfc8489)
1. [SharpSRTP](https://github.com/jimm98y/SharpSRTP) - DTLS-SRTP [RFC5764](https://www.rfc-editor.org/rfc/rfc5764) and SRTP/SRTCP [RFC3711](https://www.rfc-editor.org/rfc/rfc3711)

What it does:
1. SDP offer and answer [RFC8829](https://www.rfc-editor.org/rfc/rfc8829): the media the offer sends, of the formats accepted, received; the rest rejected
1. One transport for all media: BUNDLE [RFC9143](https://www.rfc-editor.org/rfc/rfc9143) and rtcp-mux [RFC5761](https://www.rfc-editor.org/rfc/rfc5761)
1. ICE of the offer's: an offerer of ICE lite controlled, a lite answerer of its options saying "a=ice-lite", end-of-candidates of the offer or trickled [RFC8838](https://www.rfc-editor.org/rfc/rfc8838), candidates of TCP [RFC6544](https://www.rfc-editor.org/rfc/rfc6544) and of mDNS names
1. ICE restart [RFC8445](https://www.rfc-editor.org/rfc/rfc8445): a new offer of new ICE credentials answered of the agent's new ones, the media and the DTLS association as they were
1. DTLS as the client or the server [RFC8842](https://www.rfc-editor.org/rfc/rfc8842), the peer's certificate checked against the offer's fingerprint [RFC8122](https://www.rfc-editor.org/rfc/rfc8122)
1. DTLS, RTP and RTCP told apart on the ICE transport [RFC7983](https://www.rfc-editor.org/rfc/rfc7983), their SRTP undone
1. Receiver reports [RFC3550](https://www.rfc-editor.org/rfc/rfc3550) back to the sender, and Picture Loss Indications [RFC4585](https://www.rfc-editor.org/rfc/rfc4585) on request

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
