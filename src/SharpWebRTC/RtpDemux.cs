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
    /// Finds which track of the bundle an RTP packet belongs to (RFC 9143 9.2): by its source, once bound; by its MID header
    /// extension (RFC 9143 15.2), which binds its source; by the sources the peer's description signals in each media
    /// description ("a=ssrc", RFC 5576); or by a payload type used by only one track. Otherwise it belongs to none and is
    /// dropped. What the descriptions say is fixed for each instance, and a new one is created for each new negotiation;
    /// bound sources are carried over for the tracks still being received.
    /// </summary>
    internal sealed class RtpDemux
    {
        public const string MidExtensionUri = "urn:ietf:params:rtp-hdrext:sdes:mid";

        // the most sources bound from their packets: if a peer keeps sending new ones, the rest are routed but not bound
        internal const int MaxBindings = 1024;

        public static readonly RtpDemux Empty = new RtpDemux(new List<(byte[], MediaTrack)>(), new Dictionary<uint, MediaTrack>(), new Dictionary<int, MediaTrack>(), 0, 0, 0, 0);

        private readonly List<(byte[] Mid, MediaTrack Track)> _byMid;
        private readonly Dictionary<uint, MediaTrack> _bySignaledSsrc;
        private readonly Dictionary<int, MediaTrack> _byPayloadType;
        private readonly ConcurrentDictionary<uint, MediaTrack> _bound = new ConcurrentDictionary<uint, MediaTrack>();
        // for each retransmission source the peer signals, the source it retransmits ("a=ssrc-group:FID", RFC 4588 8.1)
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

        /// <summary>The negotiated ID of the MID header extension; 0 if none.</summary>
        public int MidExtensionId { get; }

        /// <summary>The negotiated ID of the transport-wide sequence number header extension; 0 if none.</summary>
        public int TransportSequenceExtensionId { get; }

        /// <summary>The negotiated IDs of the RID and repaired RID header extensions (RFC 8852); 0 if none.</summary>
        public int RidExtensionId { get; }
        public int RepairedRidExtensionId { get; }

        /// <summary>The negotiated IDs of the audio level (RFC 6464) and video orientation header extensions; 0 if none.</summary>
        public int AudioLevelExtensionId { get; private set; }
        public int VideoOrientationExtensionId { get; private set; }

        /// <summary>
        /// Creates a demux from the received tracks, each with the peer's media description for it: the sources and MID
        /// extension it signals, and the payload types. Of the sources the previous demux bound, it keeps those whose track
        /// is still received and that are not now signaled for another track.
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

                // "a=ssrc:<ssrc> <attribute>": a source the peer sends on this track; one signaled in two media descriptions belongs to neither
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

        /// <summary>The ID that an "a=extmap" for the URI gives (RFC 8285 5): "a=extmap:&lt;id&gt;[/&lt;direction&gt;] &lt;uri&gt;"; 0 if none.</summary>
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

        /// <summary>The track of an RTP packet after SRTP decryption; null if none is known, or if the payload type is not one of the track's.</summary>
        public MediaTrack Route(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 12)
                return null;
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8));
            int payloadType = packet[1] & 0x7F;

            MediaTrack track;
            if (MidExtensionId != 0 && RtpHeader.TryFindExtension(packet, MidExtensionId, out var mid))
            {
                // a MID selects its track, whatever the source was bound to; a MID matching no track is dropped (RFC 9143 9.2)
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
            // for simulcast, bind the source to the layer its RID names (RFC 8853 5.2)
            if (RidExtensionId != 0 && track.Layers.Length > 0 && RtpHeader.TryFindExtension(packet, RidExtensionId, out var rid))
                track.BindLayer(rid, ssrc);
            return track;
        }

        /// <summary>For a retransmission source the peer signaled, the source it retransmits.</summary>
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
