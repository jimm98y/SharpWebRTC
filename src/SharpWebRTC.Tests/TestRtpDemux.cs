using SharpWebRTC.SDP;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SharpWebRTC.Tests
{
    /// <summary>
    /// Which track of the bundle an RTP packet is of: of its source bound, of its MID header extension, of the sources the
    /// peer's description signals, of a payload type of one track alone; and the header extensions read of a packet, of
    /// either form, its lengths checked.
    /// </summary>
    [TestClass]
    public class TestRtpDemux
    {
        private static RtpFormat Format(int payloadType, string name = "H264") => new RtpFormat { PayloadType = payloadType, Name = name, ClockRate = 90000 };

        private static MediaTrack Track(string kind, string mid, params int[] payloadTypes)
            => new MediaTrack(kind, mid, payloadTypes.Select(pt => Format(pt)).ToList(), MediaDirection.RecvOnly) { CurrentDirection = MediaDirection.RecvOnly };

        private static MediaDescription Remote(string kind, params string[] attributes)
        {
            var media = new MediaDescription { Kind = kind, Port = 9, Protocol = "UDP/TLS/RTP/SAVPF" };
            foreach (string attribute in attributes)
            {
                int colon = attribute.IndexOf(':');
                media.Lines.Add(colon < 0 ? SdpLine.Attribute(attribute) : SdpLine.Attribute(attribute.Substring(0, colon), attribute.Substring(colon + 1)));
            }
            return media;
        }

        // an RTP packet of the source and payload type, of the extension given - its profile and its elements - and of CSRCs
        private static byte[] Packet(uint ssrc, int payloadType, ushort profile = 0, byte[] elements = null, int csrcs = 0)
        {
            elements = elements ?? Array.Empty<byte>();
            int padded = (elements.Length + 3) / 4 * 4;
            bool extended = profile != 0;
            byte[] packet = new byte[12 + 4 * csrcs + (extended ? 4 + padded : 0) + 10];
            packet[0] = (byte)(0x80 | (extended ? 0x10 : 0) | csrcs);
            packet[1] = (byte)payloadType;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
            if (extended)
            {
                int at = 12 + 4 * csrcs;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at), profile);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at + 2), (ushort)(padded / 4));
                elements.CopyTo(packet, at + 4);
            }
            return packet;
        }

        // the one-byte element of a MID
        private static byte[] Mid(int id, string mid)
        {
            byte[] value = Encoding.ASCII.GetBytes(mid);
            return new[] { (byte)((id << 4) | (value.Length - 1)) }.Concat(value).ToArray();
        }

        [TestMethod]
        public void RoutesOfAPayloadTypeOfOneTrackAlone()
        {
            var video = Track("video", "0", 96);
            var audio = Track("audio", "1", 0);
            var second = Track("video", "2", 96);
            var demux = RtpDemux.Create(new[] { (video, Remote("video")), (audio, Remote("audio")), (second, Remote("video")) });

            Assert.AreSame(audio, demux.Route(Packet(1, 0)));
            Assert.IsNull(demux.Route(Packet(2, 96)), "of a payload type of two tracks, and of nothing else of it, none");
            Assert.IsNull(demux.Route(Packet(3, 97)), "of a payload type of none");
        }

        [TestMethod]
        public void RoutesOfTheSourcesSignaled()
        {
            var video = Track("video", "0", 96);
            var second = Track("video", "2", 96);
            var demux = RtpDemux.Create(new[]
            {
                (video, Remote("video", "ssrc:1111 cname:a", "ssrc:1111 msid:s t")),
                (second, Remote("video", "ssrc:2222 cname:a", "ssrc-group:FID 2222 2223", "ssrc:2223 cname:a")),
            });

            Assert.AreSame(video, demux.Route(Packet(1111, 96)));
            Assert.AreSame(second, demux.Route(Packet(2222, 96)));
            Assert.IsNull(demux.Route(Packet(2223, 97)), "of the source of its retransmissions, of a payload type not taken");
            Assert.IsNull(demux.Route(Packet(3333, 96)), "of a source not signaled, of a payload type of both");
        }

        [TestMethod]
        public void RoutesOfTheMidAndBindsItsSource()
        {
            var video = Track("video", "0", 96);
            var second = Track("video", "2", 96);
            var demux = RtpDemux.Create(new[]
            {
                (video, Remote("video", "extmap:3 " + RtpDemux.MidExtensionUri, "ssrc:1111 cname:a")),
                (second, Remote("video", "extmap:3 " + RtpDemux.MidExtensionUri)),
            });
            Assert.AreEqual(3, demux.MidExtensionId);

            Assert.AreSame(second, demux.Route(Packet(5555, 96, 0xBEDE, Mid(3, "2"))));
            Assert.AreSame(second, demux.Route(Packet(5555, 96)), "its source bound, of the packets after it of no MID");
            // a MID other than the source was bound to, or than the one signaled of it: the MID's (RFC 9143 9.2)
            Assert.AreSame(second, demux.Route(Packet(1111, 96, 0xBEDE, Mid(3, "2"))));
            Assert.AreSame(second, demux.Route(Packet(1111, 96)));
            Assert.IsNull(demux.Route(Packet(6666, 96, 0xBEDE, Mid(3, "9"))), "of a MID of none of the tracks");
        }

        [TestMethod]
        public void RoutesNothingOfAPayloadTypeNotOfTheTrack()
        {
            var video = Track("video", "0", 96);
            var audio = Track("audio", "1", 0);
            var demux = RtpDemux.Create(new[] { (video, Remote("video")), (audio, Remote("audio", "ssrc:1111 cname:a")) });

            Assert.IsNull(demux.Route(Packet(1111, 96)), "of the audio's source, of the video's payload type");
            Assert.AreSame(audio, demux.Route(Packet(1111, 0)));
        }

        [TestMethod]
        public void IgnoresASourceSignaledOfTwoTracks()
        {
            var video = Track("video", "0", 96);
            var second = Track("video", "2", 97);
            var demux = RtpDemux.Create(new[] { (video, Remote("video", "ssrc:1111 cname:a")), (second, Remote("video", "ssrc:1111 cname:a")) });

            // of neither of the signaling: of its payload type, which is of one alone
            Assert.AreSame(second, demux.Route(Packet(1111, 97)));
        }

        [TestMethod]
        public void KeepsTheSourcesBoundOfTheTracksStillReceived()
        {
            var video = Track("video", "0", 96);
            var audio = Track("audio", "1", 0);
            var first = RtpDemux.Create(new[] { (video, Remote("video")), (audio, Remote("audio")) });
            Assert.AreSame(video, first.Route(Packet(1111, 96)));
            Assert.AreSame(audio, first.Route(Packet(2222, 0)));

            // the video of a payload type of another track now, its source as it was bound; the audio no longer received
            var other = Track("video", "2", 96);
            var second = RtpDemux.Create(new[] { (video, Remote("video")), (other, Remote("video")) }, first);
            Assert.AreSame(video, second.Route(Packet(1111, 96)));
            Assert.IsNull(second.Route(Packet(2222, 0)));

            // a source signaled now of another track than it was bound to: the signaling's
            var third = RtpDemux.Create(new[] { (video, Remote("video")), (other, Remote("video", "ssrc:1111 cname:a")) }, second);
            Assert.AreSame(other, third.Route(Packet(1111, 96)));
        }

        [TestMethod]
        public void BindsNoMoreSourcesThanItKeeps()
        {
            var audio = Track("audio", "1", 0);
            var demux = RtpDemux.Create(new[] { (audio, Remote("audio")) });
            for (uint ssrc = 1; ssrc <= RtpDemux.MaxBindings + 10; ssrc++)
                Assert.AreSame(audio, demux.Route(Packet(ssrc, 0)), "routed, bound or not");
        }

        [TestMethod]
        public void ReadsTheExtensionsOfTheOneByteForm()
        {
            // padding, an element of ID 1 of 2 bytes, padding, the MID of ID 3
            byte[] elements = new byte[] { 0, 0x11, 0xAA, 0xBB, 0 }.Concat(Mid(3, "abc")).ToArray();
            byte[] packet = Packet(1, 96, 0xBEDE, elements, csrcs: 2);

            Assert.IsTrue(RtpHeader.TryFindExtension(packet, 3, out var mid));
            Assert.AreEqual("abc", Encoding.ASCII.GetString(mid.ToArray()));
            Assert.IsTrue(RtpHeader.TryFindExtension(packet, 1, out var other));
            CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB }, other.ToArray());
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 2, out _));
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 15, out _), "15 is no ID of the one-byte form");
        }

        [TestMethod]
        public void ReadsTheExtensionsOfTheTwoByteForm()
        {
            // padding, an element of ID 20 of no data, the MID of ID 3
            byte[] elements = { 0, 20, 0, 3, 2, (byte)'1', (byte)'0' };
            byte[] packet = Packet(1, 96, 0x1000, elements);

            Assert.IsTrue(RtpHeader.TryFindExtension(packet, 3, out var mid));
            Assert.AreEqual("10", Encoding.ASCII.GetString(mid.ToArray()));
            Assert.IsTrue(RtpHeader.TryFindExtension(packet, 20, out var empty));
            Assert.AreEqual(0, empty.Length);
        }

        [TestMethod]
        public void ReadsNothingOfAnExtensionNotWellFormed()
        {
            // of no extension bit
            byte[] packet = Packet(1, 96, 0xBEDE, Mid(3, "0"));
            packet[0] &= 0xEF;
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 3, out _));

            // of a length past the packet's end
            packet = Packet(1, 96, 0xBEDE, Mid(3, "0"));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14), 100);
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 3, out _));

            // of an element past the extension's end: of 16 bytes, in an extension of 4
            packet = Packet(1, 96, 0xBEDE, new byte[] { 0x3F, (byte)'a', (byte)'b', (byte)'c' });
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 3, out _));

            // of ID 15 before it: what follows is not read
            packet = Packet(1, 96, 0xBEDE, new byte[] { 0xF0, 0 }.Concat(Mid(3, "0")).ToArray());
            Assert.IsFalse(RtpHeader.TryFindExtension(packet, 3, out _));

            // of CSRCs past the packet's end
            Assert.IsFalse(RtpHeader.TryFindExtension(new byte[] { 0x9F, 96, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 }, 3, out _));

            // of a profile of neither form
            Assert.IsFalse(RtpHeader.TryFindExtension(Packet(1, 96, 0x1234, Mid(3, "0")), 3, out _));
        }

        [TestMethod]
        public void ReadsTheIdOfAnExtensionMap()
        {
            Assert.AreEqual(4, RtpDemux.ExtensionId(Remote("video", "extmap:2 urn:ietf:params:rtp-hdrext:toffset", "extmap:4/recvonly " + RtpDemux.MidExtensionUri), RtpDemux.MidExtensionUri));
            Assert.AreEqual(0, RtpDemux.ExtensionId(Remote("video", "extmap:2 urn:ietf:params:rtp-hdrext:toffset"), RtpDemux.MidExtensionUri));
            Assert.AreEqual(0, RtpDemux.ExtensionId(Remote("video", "extmap:x " + RtpDemux.MidExtensionUri, "extmap", "extmap:15 " + RtpDemux.MidExtensionUri), RtpDemux.MidExtensionUri));
        }
    }
}
