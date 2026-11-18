// SharpWebRTC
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
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SharpWebRTC
{
    /// <summary>
    /// Which track of the bundle an RTP packet is of (RFC 9143 9.2): of its source, once bound; of its MID header extension
    /// (RFC 9143 15.2), which binds its source; of the sources the peer's description signals of each media description
    /// ("a=ssrc", RFC 5576); of a payload type of one track alone. Else of none, and dropped. What the descriptions say is
    /// fixed of each, a new one made of each new negotiation; the sources bound are carried over of the tracks still received.
    /// </summary>
    internal sealed class RtpDemux
    {
        public const string MidExtensionUri = "urn:ietf:params:rtp-hdrext:sdes:mid";

        // of the sources bound of their packets: of a peer that names ever more of them, the rest are routed but not bound
        internal const int MaxBindings = 1024;

        public static readonly RtpDemux Empty = new RtpDemux(new List<(byte[], MediaTrack)>(), new Dictionary<uint, MediaTrack>(), new Dictionary<int, MediaTrack>(), 0, 0, 0, 0);

        private readonly List<(byte[] Mid, MediaTrack Track)> _byMid;
        private readonly Dictionary<uint, MediaTrack> _bySignaledSsrc;
        private readonly Dictionary<int, MediaTrack> _byPayloadType;
        private readonly ConcurrentDictionary<uint, MediaTrack> _bound = new ConcurrentDictionary<uint, MediaTrack>();
        // of each source of retransmissions the peer signals, the source it retransmits of ("a=ssrc-group:FID", RFC 4588 8.1)
        private readonly Dictionary<uint, uint> _rtx = new Dictionary<uint, uint>();

        private RtpDemux(List<(byte[], MediaTrack)> byMid, Dictionary<uint, MediaTrack> bySignaledSsrc, Dictionary<int, MediaTrack> byPayloadType, int midExtensionId, int transportSequenceExtensionId, int ridExtensionId, int repairedRidExtensionId)
        {
            _byMid = byMid;
            _bySignaledSsrc = bySignaledSsrc;
            _byPayloadType = byPayloadType;
            MidExtensionId = midExtensionId;
            TransportSequenceExtensionId = transportSequenceExtensionId;
            RidExtensionId = ridExtensionId;
            RepairedRidExtensionId = repairedRidExtensionId;
        }

        /// <summary>The ID of the MID header extension, as negotiated; 0 of none.</summary>
        public int MidExtensionId { get; }

        /// <summary>The ID of the transport-wide sequence number's header extension, as negotiated; 0 of none.</summary>
        public int TransportSequenceExtensionId { get; }

        /// <summary>The IDs of the RID's header extension and the repaired RID's (RFC 8852), as negotiated; 0 of none.</summary>
        public int RidExtensionId { get; }
        public int RepairedRidExtensionId { get; }

        /// <summary>The IDs of the audio level's header extension (RFC 6464) and the video orientation's, as negotiated; 0 of none.</summary>
        public int AudioLevelExtensionId { get; private set; }
        public int VideoOrientationExtensionId { get; private set; }

        /// <summary>
        /// Of the tracks received, each of the peer's media description of it: what it signals of their sources and MID
        /// extension, and their payload types. Of the sources the previous one bound, those of a track still received, and not
        /// signaled now of another.
        /// </summary>
        public static RtpDemux Create(IEnumerable<(MediaTrack Track, MediaDescription Remote)> received, RtpDemux previous = null)
        {
            var pairs = received.ToList();
            var byMid = new List<(byte[], MediaTrack)>();
            var bySignaledSsrc = new Dictionary<uint, MediaTrack>();
            var ambiguous = new HashSet<uint>();
            var payloadTypes = new Dictionary<int, MediaTrack>();
            var rtxOf = new Dictionary<uint, uint>();
            var shared = new HashSet<int>();
            int midExtensionId = 0;
            int transportSequenceExtensionId = 0;
            int ridExtensionId = 0, repairedRidExtensionId = 0, audioLevelExtensionId = 0, videoOrientationExtensionId = 0;

            foreach (var (track, remote) in pairs)
            {
                if (track.Mid != null)
                    byMid.Add((Encoding.ASCII.GetBytes(track.Mid), track));
                if (midExtensionId == 0)
                    midExtensionId = ExtensionId(remote, MidExtensionUri);
                if (transportSequenceExtensionId == 0)
                    transportSequenceExtensionId = ExtensionId(remote, RtpExtensions.TransportSequence);
                if (ridExtensionId == 0)
                    ridExtensionId = ExtensionId(remote, RtpExtensions.Rid);
                if (repairedRidExtensionId == 0)
                    repairedRidExtensionId = ExtensionId(remote, RtpExtensions.RepairedRid);
                if (audioLevelExtensionId == 0)
                    audioLevelExtensionId = ExtensionId(remote, RtpExtensions.AudioLevel);
                if (videoOrientationExtensionId == 0)
                    videoOrientationExtensionId = ExtensionId(remote, RtpExtensions.VideoOrientation);

                // "a=ssrc:<ssrc> <attribute>": a source the peer sends of it; one of two media descriptions, of neither
                foreach (string value in remote.GetAttributes("ssrc"))
                {
                    int space = value?.IndexOf(' ') ?? -1;
                    string number = space < 0 ? value : value.Substring(0, space);
                    if (!uint.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out uint ssrc))
                        continue;
                    if (bySignaledSsrc.TryGetValue(ssrc, out var other) && other != track)
                        ambiguous.Add(ssrc);
                    bySignaledSsrc[ssrc] = track;
                }

                foreach (string group in remote.GetAttributes("ssrc-group"))
                {
                    string[] parts = group?.Split(' ');
                    if (parts != null && parts.Length == 3 && parts[0] == "FID"
                        && uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint media)
                        && uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint rtx))
                        rtxOf[rtx] = media;
                }

                foreach (var format in track.Formats)
                {
                    if (payloadTypes.TryGetValue(format.PayloadType, out var other) && other != track)
                        shared.Add(format.PayloadType);
                    payloadTypes[format.PayloadType] = track;
                }
            }
            foreach (uint ssrc in ambiguous)
                bySignaledSsrc.Remove(ssrc);
            foreach (int payloadType in shared)
                payloadTypes.Remove(payloadType);

            var demux = new RtpDemux(byMid, bySignaledSsrc, payloadTypes, midExtensionId, transportSequenceExtensionId, ridExtensionId, repairedRidExtensionId);
            foreach (var pair in rtxOf)
                demux._rtx[pair.Key] = pair.Value;
            demux.AudioLevelExtensionId = audioLevelExtensionId;
            demux.VideoOrientationExtensionId = videoOrientationExtensionId;
            if (previous != null)
            {
                var tracks = new HashSet<MediaTrack>(pairs.Select(p => p.Track));
                foreach (var binding in previous._bound)
                {
                    if (tracks.Contains(binding.Value) && (!bySignaledSsrc.TryGetValue(binding.Key, out var signaled) || signaled == binding.Value))
                        demux._bound[binding.Key] = binding.Value;
                }
            }
            return demux;
        }

        /// <summary>The ID an "a=extmap" of the URI gives (RFC 8285 5): "a=extmap:&lt;id&gt;[/&lt;direction&gt;] &lt;uri&gt;"; 0 of none.</summary>
        public static int ExtensionId(MediaDescription media, string uri)
        {
            foreach (string value in media.GetAttributes("extmap"))
            {
                if (value == null)
                    continue;
                string[] parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts[1] != uri)
                    continue;
                int slash = parts[0].IndexOf('/');
                string number = slash < 0 ? parts[0] : parts[0].Substring(0, slash);
                if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id >= 1 && id <= 255 && id != 15)
                    return id;
            }
            return 0;
        }

        /// <summary>The track of an RTP packet, its SRTP undone: of none known, or of a payload type not of the track's, null.</summary>
        public MediaTrack Route(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 12)
                return null;
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8));
            int payloadType = packet[1] & 0x7F;

            MediaTrack track;
            if (MidExtensionId != 0 && RtpHeader.TryFindExtension(packet, MidExtensionId, out var mid))
            {
                // of a MID, the track of it, whatever its source was bound to: a MID of none of them, dropped (RFC 9143 9.2)
                track = TrackOfMid(mid);
                if (track == null)
                    return null;
                Bind(ssrc, track);
            }
            else if (!_bound.TryGetValue(ssrc, out track))
            {
                if (!_bySignaledSsrc.TryGetValue(ssrc, out track) && !_byPayloadType.TryGetValue(payloadType, out track))
                    return null;
                Bind(ssrc, track);
            }
            if (track.GetFormat(payloadType) == null && track.AptOf(payloadType) < 0 && !track.IsFec(payloadType))
                return null;
            // of simulcast, the layer of its RID, its source bound to it (RFC 8853 5.2)
            if (RidExtensionId != 0 && track.Layers.Length > 0 && RtpHeader.TryFindExtension(packet, RidExtensionId, out var rid))
                track.BindLayer(rid, ssrc);
            return track;
        }

        /// <summary>Of a source of retransmissions the peer signaled, the source it retransmits of.</summary>
        public bool TryGetMediaOfRtx(uint rtx, out uint media) => _rtx.TryGetValue(rtx, out media);

        private MediaTrack TrackOfMid(ReadOnlySpan<byte> mid)
        {
            foreach (var (value, track) in _byMid)
            {
                if (mid.SequenceEqual(value))
                    return track;
            }
            return null;
        }

        private void Bind(uint ssrc, MediaTrack track)
        {
            if (_bound.Count < MaxBindings || _bound.ContainsKey(ssrc))
                _bound[ssrc] = track;
        }
    }
}
