# Samples

WPF apps of the scenarios of [webrtc.github.io/samples](https://webrtc.github.io/samples/), one app of each, of one window each. They run on Windows, of .NET 10:

```
dotnet build Samples.sln
dotnet run --project PeerConnection.Basic
```

They take the sibling checkouts of [SharpMediaFoundationInterop](https://github.com/jimm98y/SharpMediaFoundationInterop) - capture, encoding, decoding and the video control - and [SharpMP4](https://github.com/jimm98y/SharpMP4) - MP4 read and recorded - as project references, next to this repository's own.

## Shared
What the apps share, so that each is of a few lines: `Shared` - and `App.xaml` and `Directory.Build.props`, of which a sample's project is one line.

- `VideoCapture` - a camera or a screen, its frames BGRA; shared with another app that holds it (Windows' Frame Server); where there is none, the bunny of `bunny.mp4` instead
- `VideoEncoder`, `VideoSender` - frames encoded of H.264 or H.265, sent on a track (RFC 6184, RFC 7798)
- `VideoReceiver` - a track's video received and decoded, shown of a `MediaControl` bound to its `Source`
- `Microphone`, `Speaker`, `AudioSender`, `AudioReceiver` - sound of 8 kHz, of G.711
- `Mp4Video`, `Mp4Recorder` - an MP4 file's video played, access units recorded to one
- `CanvasCapture` - a WPF element's picture, as a canvas's stream
- `Peers` - two peer connections of one app, of the loopback; `Signaling` - two instances of an app, over TCP of the loopback

## The samples
Of a sample of two apps (`*.Channel`, `VideoChat`), start the app twice: the second calls the first.

| webrtc.github.io | App |
|---|---|
| **getUserMedia** | |
| Basic getUserMedia demo | GetUserMedia.Basic |
| Use getUserMedia with canvas | GetUserMedia.Canvas |
| Use getUserMedia with canvas and CSS filters | GetUserMedia.Filter |
| Choose camera resolution | GetUserMedia.Resolution |
| Audio-only getUserMedia() output to local audio element | GetUserMedia.Audio |
| Audio-only getUserMedia() displaying volume | GetUserMedia.Volume |
| Record stream | GetUserMedia.Record - MP4 of H.264, not WebM |
| Screensharing with getDisplayMedia | GetUserMedia.DisplayMedia |
| Control camera pan, tilt, and zoom | GetUserMedia.PanTiltZoom - of a camera that has them |
| Control exposure | GetUserMedia.Exposure - and focus |
| **Devices** | |
| Choose camera, microphone and speaker | Devices.InputOutput |
| Choose media source and audio output | Devices.Multi |
| **Stream capture** | |
| Stream from a video element to a video element | Capture.VideoToVideo |
| Stream from a video element to a peer connection | Capture.VideoToPeerConnection - the file's H.264 sent as it is |
| Stream from a canvas element to a video element | Capture.CanvasToVideo |
| Stream from a canvas element to a peer connection | Capture.CanvasToPeerConnection |
| Record a stream from a canvas element | Capture.CanvasRecord |
| Guiding video encoding with content hints | Capture.ContentHint |
| **RTCPeerConnection** | |
| Basic peer connection demo in a single tab | PeerConnection.Basic |
| Basic peer connection demo between two tabs | PeerConnection.Channel |
| Always negotiate datachannels | PeerConnection.AlwaysNegotiateDataChannels |
| Peer connection using Perfect Negotiation | PeerConnection.PerfectNegotiation |
| Audio-only peer connection demo | PeerConnection.Audio |
| Change bandwidth on the fly | PeerConnection.Bandwidth |
| Change codecs before the call | PeerConnection.ChangeCodecs - H.264 or H.265 |
| Upgrade a call and turn video on | PeerConnection.Upgrade |
| Multiple peer connections at once | PeerConnection.Multiple |
| Forward the output of one PC into another | PeerConnection.MultipleRelay |
| Munge SDP parameters | PeerConnection.MungeSdp |
| Use pranswer when setting up a peer connection | PeerConnection.PrAnswer |
| Constraints and stats | PeerConnection.Constraints |
| RTCPeerConnection and requestVideoFrameCallback() | PeerConnection.PerFrameCallback |
| Display createOffer output for various scenarios | PeerConnection.CreateOffer |
| Use RTCDTMFSender | PeerConnection.Dtmf |
| Display peer connection states | PeerConnection.States |
| ICE candidate gathering from STUN/TURN servers | PeerConnection.TrickleIce |
| Do an ICE restart | PeerConnection.RestartIce |
| Web Audio output as input to peer connection | PeerConnection.WebAudioInput - a tone made in the app |
| Peer connection as input to Web Audio | PeerConnection.WebAudioOutput - gain and a low-pass filter |
| Measure how long renegotiation takes | PeerConnection.NegotiateTiming |
| Choose scalabilityMode before call (SVC) | PeerConnection.Svc - temporal layers of H.264 |
| **RTCDataChannel** | |
| Transmit text | DataChannel.Basic |
| Transfer a file | DataChannel.FileTransfer |
| Transfer data | DataChannel.DataTransfer |
| Basic datachannel demo between two tabs | DataChannel.Channel |
| Messaging | DataChannel.Messaging |
| **Video chat** | |
| AppRTC video chat client | VideoChat |
| **Insertable Streams** | |
| End to end encryption using WebRTC Insertable Streams | InsertableStreams.EndToEndEncryption |
| Video analyzer using WebRTC Insertable Streams | InsertableStreams.VideoAnalyzer |
| Video processing using MediaStream Insertable Streams | InsertableStreams.VideoProcessing |
| Audio processing using MediaStream Insertable Streams | InsertableStreams.AudioProcessing |
| Video cropping using MediaStream Insertable Streams in a Worker | InsertableStreams.VideoCrop |
| Integrations with WebGPU for custom video rendering | InsertableStreams.WebGpu - of WPF's 3D |

Big Buck Bunny (c) Blender Foundation, [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/).
