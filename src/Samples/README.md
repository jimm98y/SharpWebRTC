# Samples

WPF apps for the scenarios in [webrtc.github.io/samples](https://webrtc.github.io/samples/), one single-window app for each. They run on Windows with .NET 10:

```
dotnet build ../SharpWebRTC.sln
dotnet run --project PeerConnection.Basic
```

Besides this repository's own projects, they use the NuGet packages [SharpMediaFoundationInterop.WPF](https://github.com/jimm98y/SharpMediaFoundationInterop) (capture, encoding, decoding and the video control) and [SharpMP4](https://github.com/jimm98y/SharpMP4) (reading and recording MP4 files).

## Shared
The code the apps share, which keeps each app to a few lines, is in `Shared`, together with `App.xaml` and `Directory.Build.props`; thanks to them, a sample's project file is one line.

- `VideoCapture` - a camera or a screen, with BGRA frames; the camera can be shared with another app that is using it (Windows' Frame Server); if there is no camera, the bunny video in `bunny.mp4` is used instead
- `VideoEncoder`, `VideoSender` - encode frames as H.264, H.265, AV1 or VP9 and send them on a track (RFC 6184, RFC 7798, the AV1 RTP payload format, RFC 9628); AV1 and VP9 need a GPU or extension that encodes them
- `VideoReceiver` - receives and decodes a track's video, shown in a `MediaControl` bound to its `Source`
- `Microphone`, `Speaker`, `AudioSender`, `AudioReceiver` - 8 kHz sound, sent as G.711
- `Mp4Video`, `Mp4Recorder` - play an MP4 file's video, and record access units to an MP4 file
- `CanvasCapture` - captures a WPF element's picture as a canvas stream
- `Peers` - two peer connections in one app, over the loopback; `Signaling` - two instances of an app, over TCP on the loopback

## The samples
For a sample that needs two apps (`*.Channel`, `VideoChat`), start the app twice: the second instance calls the first.

| webrtc.github.io | App |
|---|---|
| **getUserMedia** | |
| Basic getUserMedia demo | GetUserMedia.Basic |
| Use getUserMedia with canvas | GetUserMedia.Canvas |
| Use getUserMedia with canvas and CSS filters | GetUserMedia.Filter |
| Choose camera resolution | GetUserMedia.Resolution |
| Audio-only getUserMedia() output to local audio element | GetUserMedia.Audio |
| Audio-only getUserMedia() displaying volume | GetUserMedia.Volume |
| Record stream | GetUserMedia.Record - H.264 in MP4, not WebM |
| Screensharing with getDisplayMedia | GetUserMedia.DisplayMedia |
| Control camera pan, tilt, and zoom | GetUserMedia.PanTiltZoom - on a camera that supports them |
| Control exposure | GetUserMedia.Exposure - focus too |
| **Devices** | |
| Choose camera, microphone and speaker | Devices.InputOutput |
| Choose media source and audio output | Devices.Multi |
| **Stream capture** | |
| Stream from a video element to a video element | Capture.VideoToVideo |
| Stream from a video element to a peer connection | Capture.VideoToPeerConnection - the file's H.264 sent unchanged |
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
| Change codecs before the call | PeerConnection.ChangeCodecs - H.264, H.265, AV1 or VP9 |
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
| Web Audio output as input to peer connection | PeerConnection.WebAudioInput - a tone generated in the app |
| Peer connection as input to Web Audio | PeerConnection.WebAudioOutput - gain and a low-pass filter |
| Measure how long renegotiation takes | PeerConnection.NegotiateTiming |
| Choose scalabilityMode before call (SVC) | PeerConnection.Svc - H.264 temporal layers |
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
| Integrations with WebGPU for custom video rendering | InsertableStreams.WebGpu - using WPF's 3D |

Big Buck Bunny (c) Blender Foundation, [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/).
