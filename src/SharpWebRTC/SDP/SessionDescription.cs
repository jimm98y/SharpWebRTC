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
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SharpWebRTC.SDP
{
    /// <summary>
    /// An SDP line (RFC 8866 5): its one-letter type and its value. For an attribute ("a="), also its name and the value after
    /// the colon, if it has one.
    /// </summary>
    public sealed class SdpLine
    {
        public SdpLine(char type, string value)
        {
            Type = type;
            Value = value ?? "";
        }

        public char Type { get; }
        public string Value { get; }

        public bool IsAttribute => Type == 'a';

        /// <summary>For "a=rtpmap:96 H264/90000", "rtpmap"; for "a=rtcp-mux", "rtcp-mux".</summary>
        public string AttributeName
        {
            get
            {
                if (!IsAttribute)
                    return null;
                int colon = Value.IndexOf(':');
                return colon < 0 ? Value : Value.Substring(0, colon);
            }
        }

        /// <summary>For "a=rtpmap:96 H264/90000", "96 H264/90000"; for a flag, null.</summary>
        public string AttributeValue
        {
            get
            {
                if (!IsAttribute)
                    return null;
                int colon = Value.IndexOf(':');
                return colon < 0 ? null : Value.Substring(colon + 1);
            }
        }

        public static SdpLine Attribute(string name, string value = null) => new SdpLine('a', value == null ? name : name + ":" + value);

        public override string ToString() => Type + "=" + Value;
    }

    /// <summary>
    /// An RTP payload format in a media description (RFC 8866 6.6, 6.15): its payload type, with its "a=rtpmap", "a=fmtp" and
    /// "a=rtcp-fb" (RFC 4585) lines. A static payload type without an rtpmap gets the name RFC 3551 gives it.
    /// </summary>
    public sealed class RtpFormat
    {
        public int PayloadType { get; set; }

        /// <summary>The encoding name, as written in the rtpmap: "H264", "opus", "PCMU".</summary>
        public string Name { get; set; }
        public int ClockRate { get; set; }
        public int Channels { get; set; } = 1;
        public string Parameters { get; set; }
        public List<string> Feedback { get; } = new List<string>();

        /// <summary>The fmtp parameters, such as "profile-level-id=42e01f;packetization-mode=1", as a dictionary whose names are compared case-insensitively.</summary>
        public IDictionary<string, string> GetParameters()
        {
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(Parameters))
                return parameters;
            foreach (string part in Parameters.Split(';'))
            {
                string item = part.Trim();
                if (item.Length == 0)
                    continue;
                int equals = item.IndexOf('=');
                if (equals < 0)
                    parameters[item] = "";
                else
                    parameters[item.Substring(0, equals).Trim()] = item.Substring(equals + 1).Trim();
            }
            return parameters;
        }

        public override string ToString() => $"{PayloadType} {Name}/{ClockRate}{(Channels > 1 ? "/" + Channels.ToString(CultureInfo.InvariantCulture) : "")}";
    }

    /// <summary>
    /// A media description (RFC 8866 5.14): its "m=" line (kind, port, protocol, formats) and the lines after it, up to the
    /// next one.
    /// </summary>
    public sealed class MediaDescription
    {
        public string Kind { get; set; }
        public int Port { get; set; }
        public string Protocol { get; set; }
        public List<string> FormatIds { get; } = new List<string>();
        public List<SdpLine> Lines { get; } = new List<SdpLine>();

        public string GetAttribute(string name) => Lines.FirstOrDefault(l => l.IsAttribute && l.AttributeName == name)?.AttributeValue;

        public IEnumerable<string> GetAttributes(string name) => Lines.Where(l => l.IsAttribute && l.AttributeName == name).Select(l => l.AttributeValue);

        public bool HasAttribute(string name) => Lines.Any(l => l.IsAttribute && l.AttributeName == name);

        public string Mid => GetAttribute("mid");

        /// <summary>Its direction ("sendrecv", "sendonly", "recvonly", "inactive"), from its own line, otherwise from the session's.</summary>
        public string GetDirection(SessionDescription session)
        {
            foreach (string direction in new[] { "sendrecv", "sendonly", "recvonly", "inactive" })
            {
                if (HasAttribute(direction))
                    return direction;
            }
            foreach (string direction in new[] { "sendrecv", "sendonly", "recvonly", "inactive" })
            {
                if (session != null && session.HasAttribute(direction))
                    return direction;
            }
            return "sendrecv";
        }

        /// <summary>The RTP formats it offers, in its order of preference.</summary>
        public List<RtpFormat> GetFormats()
        {
            // collect each payload type's rtpmap, fmtp and rtcp-fb lines in one pass over the lines: a separate pass for each
            // format would cost formats times lines, which takes hours for a description with thousands of each
            var rtpmaps = new Dictionary<string, string>(StringComparer.Ordinal);
            var fmtps = new Dictionary<string, string>(StringComparer.Ordinal);
            var feedback = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var anyFeedback = new List<string>();
            foreach (var line in Lines)
            {
                if (!line.IsAttribute)
                    continue;
                string name = line.AttributeName;
                if (name != "rtpmap" && name != "fmtp" && name != "rtcp-fb")
                    continue;
                string value = line.AttributeValue;
                int space = value == null ? -1 : value.IndexOf(' ');
                if (space <= 0)
                    continue;
                string id = value.Substring(0, space);
                string rest = value.Substring(space + 1).Trim();
                if (name == "rtpmap")
                {
                    if (!rtpmaps.ContainsKey(id))
                        rtpmaps[id] = rest;
                }
                else if (name == "fmtp")
                {
                    if (!fmtps.ContainsKey(id))
                        fmtps[id] = rest;
                }
                else if (id == "*")
                {
                    anyFeedback.Add(rest);
                }
                else
                {
                    if (!feedback.TryGetValue(id, out var list))
                        feedback[id] = list = new List<string>();
                    list.Add(rest);
                }
            }

            var formats = new List<RtpFormat>();
            var seen = new HashSet<int>();
            foreach (string id in FormatIds)
            {
                if (!int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int payloadType) || payloadType < 0 || payloadType > 127 || !seen.Add(payloadType))
                    continue;
                var format = new RtpFormat { PayloadType = payloadType };

                if (rtpmaps.TryGetValue(id, out string rtpmap))
                {
                    string[] encoding = rtpmap.Split('/');
                    format.Name = encoding[0];
                    if (encoding.Length > 1)
                    {
                        if (!int.TryParse(encoding[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int clockRate) || clockRate <= 0)
                            continue;
                        format.ClockRate = clockRate;
                    }
                    if (encoding.Length > 2)
                    {
                        if (!int.TryParse(encoding[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int channels) || channels <= 0)
                            continue;
                        format.Channels = channels;
                    }
                }
                else if (!ApplyStaticPayloadType(format))
                {
                    continue;
                }

                fmtps.TryGetValue(id, out string parameters);
                format.Parameters = parameters;
                if (feedback.TryGetValue(id, out var own))
                    format.Feedback.AddRange(own);
                format.Feedback.AddRange(anyFeedback);
                formats.Add(format);
            }
            return formats;
        }

        // RFC 3551 6: the static payload types a WebRTC peer may send without an rtpmap
        private static bool ApplyStaticPayloadType(RtpFormat format)
        {
            switch (format.PayloadType)
            {
                case 0: format.Name = "PCMU"; format.ClockRate = 8000; return true;
                case 8: format.Name = "PCMA"; format.ClockRate = 8000; return true;
                case 9: format.Name = "G722"; format.ClockRate = 8000; return true;
                default: return false;
            }
        }

        public void WriteTo(StringBuilder sb)
        {
            sb.Append("m=").Append(Kind).Append(' ').Append(Port.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(Protocol).Append(' ').Append(string.Join(" ", FormatIds)).Append("\r\n");
            foreach (var line in Lines)
                sb.Append(line).Append("\r\n");
        }
    }

    /// <summary>
    /// An SDP session description (RFC 8866): the session-level lines, then each media description. Unknown lines are kept
    /// as they are, in their original order.
    /// </summary>
    public sealed class SessionDescription
    {
        public List<SdpLine> Lines { get; } = new List<SdpLine>();
        public List<MediaDescription> Media { get; } = new List<MediaDescription>();

        public string GetAttribute(string name) => Lines.FirstOrDefault(l => l.IsAttribute && l.AttributeName == name)?.AttributeValue;

        public bool HasAttribute(string name) => Lines.Any(l => l.IsAttribute && l.AttributeName == name);

        /// <summary>An attribute from a media description, otherwise from the session; used for the ICE credentials, fingerprint and setup.</summary>
        public string GetAttribute(MediaDescription media, string name) => media?.GetAttribute(name) ?? GetAttribute(name);

        /// <summary>The mids in its BUNDLE group (RFC 9143); empty if there is none.</summary>
        public IReadOnlyList<string> BundleGroup
        {
            get
            {
                foreach (var line in Lines.Where(l => l.IsAttribute && l.AttributeName == "group"))
                {
                    string[] parts = line.AttributeValue.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && parts[0] == "BUNDLE")
                        return parts.Skip(1).ToList();
                }
                return new List<string>();
            }
        }

        /// <summary>The longest description that is parsed: a browser's, with every candidate, is tens of kilobytes.</summary>
        public const int MaxLength = 1 << 20;

        /// <exception cref="ArgumentException">The description is longer than <see cref="MaxLength"/>.</exception>
        /// <exception cref="FormatException">A media line is malformed.</exception>
        public static SessionDescription Parse(string sdp)
        {
            if (sdp == null)
                throw new ArgumentNullException(nameof(sdp));
            if (sdp.Length > MaxLength)
                throw new ArgumentException($"A session description is of {MaxLength} characters at most.", nameof(sdp));

            var session = new SessionDescription();
            MediaDescription media = null;
            foreach (string raw in sdp.Split('\n'))
            {
                string text = raw.TrimEnd('\r');
                if (text.Length < 2 || text[1] != '=')
                    continue;
                var line = new SdpLine(text[0], text.Substring(2));

                if (line.Type == 'm')
                {
                    string[] parts = line.Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3)
                        throw new FormatException($"Malformed media line: {text}");
                    media = new MediaDescription
                    {
                        Kind = parts[0],
                        // "9/2": a port and a number of ports
                        Port = int.TryParse(parts[1].Split('/')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port >= 0 && port <= 65535
                            ? port
                            : throw new FormatException($"Malformed media line: {text}"),
                        Protocol = parts[2],
                    };
                    media.FormatIds.AddRange(parts.Skip(3));
                    session.Media.Add(media);
                }
                else if (media != null)
                {
                    media.Lines.Add(line);
                }
                else
                {
                    session.Lines.Add(line);
                }
            }
            return session;
        }

        public override string ToString()
        {
            var sb = new StringBuilder();
            foreach (var line in Lines)
                sb.Append(line).Append("\r\n");
            foreach (var media in Media)
                media.WriteTo(sb);
            return sb.ToString();
        }
    }
}
