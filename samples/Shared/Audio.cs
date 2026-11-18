using SharpMediaFoundationInterop;
using SharpMediaFoundationInterop.Input;
using SharpMediaFoundationInterop.Output;
using SharpWebRTC;

namespace Samples
{
    /// <summary>Sound of 8 kHz, of one channel, 16 bit: in frames of 20 ms, G.711 sends.</summary>
    public static class Pcm
    {
        public const int SampleRate = 8000, FrameBytes = 320, FrameSamples = 160;

        /// <summary>How loud a frame is, of 0 to 1: the root of its mean square.</summary>
        public static double Level(byte[] pcm)
        {
            double sum = 0;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                double sample = (short)(pcm[i] | (pcm[i + 1] << 8)) / 32768.0;
                sum += sample * sample;
            }
            return Math.Sqrt(sum / (pcm.Length / 2));
        }

        // G.711 of ITU-T: mu-law (PCMU) and A-law (PCMA)
        public static byte ToMuLaw(short sample)
        {
            int sign = sample < 0 ? 0x80 : 0, magnitude = Math.Min(Math.Abs((int)sample), 32635) + 0x84, exponent = 7;
            for (int mask = 0x4000; (magnitude & mask) == 0 && exponent > 0; mask >>= 1) exponent--;
            return (byte)~(sign | (exponent << 4) | ((magnitude >> (exponent + 3)) & 0x0F));
        }

        public static short FromMuLaw(byte value)
        {
            value = (byte)~value;
            int magnitude = ((((value & 0x0F) << 3) + 0x84) << ((value & 0x70) >> 4)) - 0x84;
            return (short)((value & 0x80) != 0 ? -magnitude : magnitude);
        }

        public static byte ToALaw(short sample)
        {
            int sign = sample >= 0 ? 0x80 : 0, magnitude = Math.Min(Math.Abs((int)sample), 32767) >> 3, exponent = 0;
            for (int m = magnitude >> 5; m > 0 && exponent < 7; m >>= 1) exponent++;
            int mantissa = exponent == 0 ? magnitude >> 1 : (magnitude >> exponent) & 0x0F;
            return (byte)((sign | (exponent << 4) | mantissa) ^ 0x55);
        }

        public static short FromALaw(byte value)
        {
            value ^= 0x55;
            int exponent = (value & 0x70) >> 4, mantissa = value & 0x0F;
            int magnitude = exponent == 0 ? (mantissa << 4) + 8 : ((mantissa << 4) + 0x108) << (exponent - 1);
            return (short)((value & 0x80) != 0 ? magnitude : -magnitude);
        }
    }

    public static class Tones
    {
        /// <summary>A frame of a sine of the frequency given, the frame-th of it: of frames one after another, a tone.</summary>
        public static byte[] Sine(double frequency, long frame, double volume = 0.3)
        {
            var pcm = new byte[Pcm.FrameBytes];
            for (int i = 0; i < Pcm.FrameSamples; i++)
            {
                short sample = (short)(volume * 32767 * Math.Sin(2 * Math.PI * frequency * (frame * Pcm.FrameSamples + i) / Pcm.SampleRate));
                (pcm[2 * i], pcm[2 * i + 1]) = ((byte)sample, (byte)(sample >> 8));
            }
            return pcm;
        }
    }

    /// <summary>Sound made of a function of each frame - a tone, say - in frames of 20 ms as they are due, on a thread of its own until disposed.</summary>
    public sealed class AudioGenerator : IDisposable
    {
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        public AudioGenerator(Func<long, byte[]> frame) => new Thread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (long i = 0; !_stop.IsCancellationRequested; i++)
            {
                while (clock.ElapsedMilliseconds < i * 20)
                    Thread.Sleep(1);
                Frame?.Invoke(frame(i));
            }
        }) { IsBackground = true }.Start();

        public event Action<byte[]> Frame;

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>A microphone's sound, in frames of 20 ms of <see cref="Pcm"/>, until disposed.</summary>
    public sealed class Microphone : IDisposable
    {
        // held until disposed: of none, the device would be finalized while it records
        private static readonly HashSet<Microphone> Recording = new HashSet<Microphone>();

        private readonly IAudioInput _input;
        private readonly byte[] _frame = new byte[Pcm.FrameBytes];
        private int _filled;

        public Microphone(MediaDevice device = null)
        {
            _input = MediaDevices.CreateAudioInput(Pcm.SampleRate, 1, 16, device);
            _input.FrameReceived += (s, e) =>
            {
                for (int offset = 0; offset < e.Data.Length;)
                {
                    int count = Math.Min(e.Data.Length - offset, _frame.Length - _filled);
                    Buffer.BlockCopy(e.Data, offset, _frame, _filled, count);
                    offset += count;
                    if ((_filled += count) == _frame.Length)
                    {
                        _filled = 0;
                        Level = Pcm.Level(_frame);
                        Frame?.Invoke(_frame);
                    }
                }
            };
            _input.Initialize();
            lock (Recording)
                Recording.Add(this);
        }

        /// <summary>Of each frame, on a thread of the device's: valid while it is raised.</summary>
        public event Action<byte[]> Frame;

        public double Level { get; private set; }

        public void Dispose()
        {
            lock (Recording)
                Recording.Remove(this);
            _input.Dispose();
        }
    }

    /// <summary>Sound played, of <see cref="Pcm"/>.</summary>
    public sealed class Speaker : IDisposable
    {
        private readonly IAudioOutput _output;

        public Speaker(MediaDevice device = null)
        {
            _output = MediaDevices.CreateAudioOutput(Pcm.SampleRate, 1, 16, device);
            _output.Initialize();
        }

        public void Play(byte[] pcm)
        {
            // of no more than 200 ms queued: of a sender's clock a little faster than ours, the sound kept up with
            if (_output.QueuedFrames < 10)
                _output.Enqueue(pcm, (uint)pcm.Length);
        }

        public void Dispose() => _output.Dispose();
    }

    /// <summary>Frames of <see cref="Pcm"/> sent on a track, of G.711.</summary>
    public sealed class AudioSender
    {
        private readonly PeerConnection _pc;
        private readonly MediaTrack _track;
        private readonly byte[] _payload = new byte[Pcm.FrameSamples];
        private uint _timestamp;

        public AudioSender(PeerConnection pc, MediaTrack track) => (_pc, _track) = (pc, track);

        public void Send(byte[] pcm)
        {
            var format = _track.Formats.FirstOrDefault(f => f.Name == "PCMU" || f.Name == "PCMA");
            if (format == null)
                return;
            for (int i = 0; i < _payload.Length; i++)
            {
                short sample = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
                _payload[i] = format.Name == "PCMU" ? Pcm.ToMuLaw(sample) : Pcm.ToALaw(sample);
            }
            _pc.SendRtp(_track, _payload, _timestamp, false, format.PayloadType);
            _timestamp += Pcm.FrameSamples;
        }
    }

    /// <summary>A track's sound received, of G.711, decoded, and played where a speaker is given.</summary>
    public sealed class AudioReceiver
    {
        public AudioReceiver(PeerConnection pc, MediaTrack track = null, Speaker speaker = null)
        {
            pc.RtpPacketReceived += (s, e) =>
            {
                if (e.Track.Kind != "audio" || (track != null && e.Track != track) || (e.Format?.Name != "PCMU" && e.Format?.Name != "PCMA"))
                    return;
                bool mu = e.Format.Name == "PCMU";
                var pcm = new byte[e.PayloadCount * 2];
                for (int i = 0; i < e.PayloadCount; i++)
                {
                    short sample = mu ? Pcm.FromMuLaw(e.Buffer[e.PayloadOffset + i]) : Pcm.FromALaw(e.Buffer[e.PayloadOffset + i]);
                    pcm[2 * i] = (byte)sample;
                    pcm[2 * i + 1] = (byte)(sample >> 8);
                }
                Process?.Invoke(pcm);
                Level = Pcm.Level(pcm);
                Frame?.Invoke(pcm);
                speaker?.Play(pcm);
            };
        }

        /// <summary>Of each frame decoded, before it is played: changed in place.</summary>
        public Action<byte[]> Process { get; set; }

        /// <summary>Of each frame decoded.</summary>
        public event Action<byte[]> Frame;

        public double Level { get; private set; }
    }
}
