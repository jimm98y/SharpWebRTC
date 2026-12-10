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

using System;
using System.Buffers.Binary;

namespace SharpWebRTC
{
    /// <summary>
    /// Reads the header extensions of an RTP packet (RFC 8285): the one-byte form, with profile 0xBEDE, or the two-byte
    /// form, with 0x100X. For packets from the peer, every length is checked against the packet's length.
    /// </summary>
    internal static class RtpHeader
    {
        private const int FixedLength = 12;
        private const ushort OneByteProfile = 0xBEDE;
        private const ushort TwoByteProfile = 0x1000;

        /// <summary>Finds the value of the extension with the given ID, if the packet has it.</summary>
        public static bool TryFindExtension(ReadOnlySpan<byte> packet, int id, out ReadOnlySpan<byte> value)
        {
            value = default;
            if (id < 1 || id > 255 || packet.Length < FixedLength || (packet[0] & 0x10) == 0)
                return false;
            // the extension follows the CSRCs: its profile, then its length in 32-bit words
            int at = FixedLength + 4 * (packet[0] & 0x0F);
            if (packet.Length < at + 4)
                return false;
            ushort profile = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at));
            int length = 4 * BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at + 2));
            at += 4;
            if (packet.Length < at + length)
                return false;
            var elements = packet.Slice(at, length);

            if (profile == OneByteProfile)
            {
                // one-byte form: a 4-bit ID and a 4-bit length minus one; a 0 byte is padding; at ID 15, stop reading
                if (id > 14)
                    return false;
                int i = 0;
                while (i < elements.Length)
                {
                    byte first = elements[i++];
                    if (first == 0)
                        continue;
                    int elementId = first >> 4;
                    int size = (first & 0x0F) + 1;
                    if (elementId == 15 || i + size > elements.Length)
                        return false;
                    if (elementId == id)
                    {
                        value = elements.Slice(i, size);
                        return true;
                    }
                    i += size;
                }
            }
            else if ((profile & 0xFFF0) == TwoByteProfile)
            {
                // two-byte form: an ID byte and a length byte (0 to 255); an ID of 0 is padding
                int i = 0;
                while (i < elements.Length)
                {
                    byte elementId = elements[i];
                    if (elementId == 0)
                    {
                        i++;
                        continue;
                    }
                    if (i + 2 > elements.Length)
                        return false;
                    int size = elements[i + 1];
                    i += 2;
                    if (i + size > elements.Length)
                        return false;
                    if (elementId == id)
                    {
                        value = elements.Slice(i, size);
                        return true;
                    }
                    i += size;
                }
            }
            return false;
        }
    }
}
