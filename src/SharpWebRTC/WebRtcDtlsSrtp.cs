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

using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Tls;
using SharpSRTP.DTLSSRTP;

namespace SharpWebRTC
{
    /// <summary>
    /// The SRTP protection profiles of WebRTC (RFC 8827 6.5: AES128_CM_HMAC_SHA1_80 required, AEAD_AES_128_GCM recommended),
    /// in the order browsers offer them: not the double encryption of RFC 8723, which is PERC's, of conferences.
    /// </summary>
    internal static class WebRtcProtectionProfiles
    {
        public static int[] Get() => new[]
        {
            ExtendedSrtpProtectionProfile.SRTP_AEAD_AES_256_GCM,
            ExtendedSrtpProtectionProfile.SRTP_AEAD_AES_128_GCM,
            ExtendedSrtpProtectionProfile.SRTP_AES128_CM_HMAC_SHA1_80,
            ExtendedSrtpProtectionProfile.SRTP_AES128_CM_HMAC_SHA1_32,
        };
    }

    /// <summary>The DTLS-SRTP client of a WebRTC answerer that is "active": of WebRTC's protection profiles.</summary>
    internal sealed class WebRtcDtlsSrtpClient : DtlsSrtpClient
    {
        public WebRtcDtlsSrtpClient(Certificate certificate, AsymmetricKeyParameter privateKey) : base(certificate, privateKey)
        {
        }

        protected override int[] GetSupportedProtectionProfiles() => WebRtcProtectionProfiles.Get();
    }

    /// <summary>The DTLS-SRTP server of a WebRTC answerer that is "passive": of WebRTC's protection profiles, of no MKI (RFC 8827 6.5).</summary>
    internal sealed class WebRtcDtlsSrtpServer : DtlsSrtpServer
    {
        public WebRtcDtlsSrtpServer(Certificate certificate, AsymmetricKeyParameter privateKey) : base(certificate, privateKey)
        {
            ForceDisableMKI = true;
        }

        protected override int[] GetSupportedProtectionProfiles() => WebRtcProtectionProfiles.Get();
    }
}
