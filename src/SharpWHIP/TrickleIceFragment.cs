// SharpWHIP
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
using System.Text;

namespace SharpWHIP
{
    /// <summary>A media description in a <see cref="TrickleIceFragment"/>: its candidates, identified by its mid.</summary>
    public sealed class TrickleIceMedia
    {
        /// <summary>The media line after "m=", such as "audio 9 UDP/TLS/RTP/SAVPF 0"; if none is given, "audio 9 UDP/TLS/RTP/SAVPF 0".</summary>
        public string MediaLine { get; set; }

        /// <summary>The mid of the offer's media description that the candidates belong to.</summary>
        public string Mid { get; set; }

        /// <summary>The candidates, each as "candidate:..." - the form used by RTCIceCandidate.candidate.</summary>
        public List<string> Candidates { get; } = new List<string>();

        /// <summary>Whether the fragment says this media description has no more candidates ("a=end-of-candidates").</summary>
        public bool EndOfCandidates { get; set; }
    }

    /// <summary>
    /// A trickle ICE SDP fragment (RFC 8840 9, "application/trickle-ice-sdpfrag"), the body of a WHIP or WHEP PATCH to a
    /// session: the ICE credentials of the side that sends it, and the candidates for each media description.
    /// </summary>
    public sealed class TrickleIceFragment
    {
        public const string ContentType = "application/trickle-ice-sdpfrag";

        /// <summary>The longest fragment parsed: a longer one throws a <see cref="FormatException"/>.</summary>
        public const int MaxLength = 65536;

        /// <summary>"a=ice-ufrag": new credentials from the sending side mean an ICE restart.</summary>
        public string Ufrag { get; set; }

        /// <summary>"a=ice-pwd".</summary>
        public string Password { get; set; }

        public List<TrickleIceMedia> Media { get; } = new List<TrickleIceMedia>();

        /// <summary>Every candidate in the fragment, across all its media descriptions.</summary>
        public IEnumerable<string> Candidates
        {
            get
            {
                foreach (var media in Media)
                    foreach (string candidate in media.Candidates)
                        yield return candidate;
            }
        }

        /// <summary>
        /// Parses a fragment. Its session level (before the first "m=") gives the ICE credentials; credentials given in a
        /// media description apply to all of them, as with a bundle. Candidates outside any media description go into one
        /// with no mid. Unused lines are skipped.
        /// </summary>
        /// <exception cref="FormatException">The fragment is longer than <see cref="MaxLength"/>, or a candidate has no value.</exception>
        public static TrickleIceFragment Parse(string fragment)
        {
            if (fragment == null)
                throw new ArgumentNullException(nameof(fragment));
            if (fragment.Length > MaxLength)
                throw new FormatException($"The fragment is longer than {MaxLength} characters.");

            var result = new TrickleIceFragment();
            TrickleIceMedia media = null;
            foreach (string raw in fragment.Split('\n'))
            {
                string line = raw.TrimEnd('\r').Trim();
                if (line.Length < 2 || line[1] != '=')
                    continue;
                string value = line.Substring(2);
                if (line[0] == 'm')
                {
                    media = new TrickleIceMedia { MediaLine = value };
                    result.Media.Add(media);
                    continue;
                }
                if (line[0] != 'a')
                    continue;

                int colon = value.IndexOf(':');
                string name = colon < 0 ? value : value.Substring(0, colon);
                string attribute = colon < 0 ? null : value.Substring(colon + 1).Trim();
                switch (name)
                {
                    case "ice-ufrag":
                        result.Ufrag = attribute;
                        break;
                    case "ice-pwd":
                        result.Password = attribute;
                        break;
                    case "mid":
                        if (media == null)
                        {
                            media = new TrickleIceMedia();
                            result.Media.Add(media);
                        }
                        media.Mid = attribute;
                        break;
                    case "candidate":
                        if (string.IsNullOrEmpty(attribute))
                            throw new FormatException("A candidate of the fragment has no value.");
                        if (media == null)
                        {
                            media = new TrickleIceMedia();
                            result.Media.Add(media);
                        }
                        media.Candidates.Add("candidate:" + attribute);
                        break;
                    case "end-of-candidates":
                        if (media == null)
                        {
                            media = new TrickleIceMedia();
                            result.Media.Add(media);
                        }
                        media.EndOfCandidates = true;
                        break;
                }
            }
            return result;
        }

        /// <summary>The fragment as SDP with CRLF line endings: the credentials, then each media description with its candidates.</summary>
        public override string ToString()
        {
            var sdp = new StringBuilder();
            if (Ufrag != null)
                sdp.Append("a=ice-ufrag:").Append(Ufrag).Append("\r\n");
            if (Password != null)
                sdp.Append("a=ice-pwd:").Append(Password).Append("\r\n");
            foreach (var media in Media)
            {
                sdp.Append("m=").Append(media.MediaLine ?? "audio 9 UDP/TLS/RTP/SAVPF 0").Append("\r\n");
                if (media.Mid != null)
                    sdp.Append("a=mid:").Append(media.Mid).Append("\r\n");
                foreach (string candidate in media.Candidates)
                {
                    string value = candidate.StartsWith("a=", StringComparison.Ordinal) ? candidate.Substring(2) : candidate;
                    sdp.Append("a=").Append(value).Append("\r\n");
                }
                if (media.EndOfCandidates)
                    sdp.Append("a=end-of-candidates\r\n");
            }
            return sdp.ToString();
        }

        /// <summary>
        /// Returns the description (an offer or an answer) with this fragment's ICE credentials and candidates in place of its
        /// own, as its next version: on a WHIP or WHEP ICE restart, this turns the side's previous description into the one
        /// matching the restart's fragment. Candidates of a media description with a mid go into the description's media
        /// description with that mid; those with no mid go into its first.
        /// </summary>
        public string ApplyTo(string description)
        {
            if (description == null)
                throw new ArgumentNullException(nameof(description));

            var sdp = new StringBuilder();
            string mid = null;
            bool inMedia = false, firstMedia = true;
            void EndMedia()
            {
                if (!inMedia)
                    return;
                foreach (var media in Media)
                {
                    if ((media.Mid != null && media.Mid == mid) || (media.Mid == null && firstMedia))
                    {
                        foreach (string candidate in media.Candidates)
                            sdp.Append("a=").Append(candidate.StartsWith("a=", StringComparison.Ordinal) ? candidate.Substring(2) : candidate).Append("\r\n");
                        if (media.EndOfCandidates)
                            sdp.Append("a=end-of-candidates\r\n");
                    }
                }
                firstMedia = false;
            }

            foreach (string raw in description.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
            {
                string line = raw;
                if (line.StartsWith("m=", StringComparison.Ordinal))
                {
                    EndMedia();
                    inMedia = true;
                    mid = null;
                }
                else if (line.StartsWith("a=mid:", StringComparison.Ordinal))
                    mid = line.Substring("a=mid:".Length).Trim();
                else if (line.StartsWith("a=candidate:", StringComparison.Ordinal) || line == "a=end-of-candidates")
                    continue;
                else if (line.StartsWith("a=ice-ufrag:", StringComparison.Ordinal) && Ufrag != null)
                    line = "a=ice-ufrag:" + Ufrag;
                else if (line.StartsWith("a=ice-pwd:", StringComparison.Ordinal) && Password != null)
                    line = "a=ice-pwd:" + Password;
                else if (line.StartsWith("o=", StringComparison.Ordinal))
                {
                    // "o=<username> <sess-id> <sess-version> ...": a changed description gets the next version (RFC 3264 8)
                    string[] origin = line.Split(' ');
                    if (origin.Length > 2 && ulong.TryParse(origin[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong version))
                    {
                        origin[2] = (version + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        line = string.Join(" ", origin);
                    }
                }
                sdp.Append(line).Append("\r\n");
            }
            EndMedia();
            return sdp.ToString();
        }
    }
}
