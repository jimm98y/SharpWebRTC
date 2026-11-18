using SharpISOBMFF;
using SharpMP4.Builders;
using SharpMP4.Readers;
using SharpMP4.Tracks;
using System.Diagnostics;

namespace Samples
{
    /// <summary>
    /// The H.264 video of an MP4 file, played in a loop as it was recorded: each access unit as Annex B, its parameter sets in
    /// front of each key frame, of its time on the 90 kHz clock of RTP. On a thread of its own, until disposed.
    /// </summary>
    public sealed class Mp4Video : IDisposable
    {
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        /// <summary>Of the file given, or of the bunny next to the app.</summary>
        public Mp4Video(string path = null) => new Thread(() => Run(path ?? Path.Combine(AppContext.BaseDirectory, "bunny.mp4"))) { IsBackground = true }.Start();

        /// <summary>Of each access unit, Annex B, of its length and its timestamp of 90 kHz.</summary>
        public event Action<byte[], int, uint> AccessUnit;

        private void Run(string path)
        {
            var clock = Stopwatch.StartNew();
            var au = new MemoryStream();
            long played = 0;
            while (!_stop.IsCancellationRequested)
            {
                using var file = new BufferedStream(File.OpenRead(path));
                var mp4 = new Container();
                mp4.Read(new IsoStream(file));
                using var reader = new VideoReader();
                reader.Parse(mp4);
                var track = reader.GetTracks().First(t => t.HandlerType == HandlerTypes.Video);
                var parameterSets = track.GetContainerSamples().ToArray();
                long start = -1, last = 0;
                for (MediaSample sample; !_stop.IsCancellationRequested && (sample = reader.ReadSample(track.TrackID)) != null;)
                {
                    au.SetLength(0);
                    if (sample.IsRandomAccessPoint)
                        foreach (var set in parameterSets)
                            Write(au, set);
                    foreach (var unit in reader.ParseSample(track.TrackID, sample.Data))
                        Write(au, unit);
                    if (start < 0)
                        start = sample.PTS;
                    last = (sample.PTS - start) * 90000 / track.Timescale;
                    // shown at its time
                    long due = (played + last) * 10000 / 90;
                    if (due > clock.Elapsed.Ticks)
                        Thread.Sleep(TimeSpan.FromTicks(due - clock.Elapsed.Ticks));
                    AccessUnit?.Invoke(au.GetBuffer(), (int)au.Length, (uint)(played + last));
                }
                played += last + 3000;
            }
        }

        private static void Write(MemoryStream au, ArraySegment<byte> unit)
        {
            au.Write(new byte[] { 0, 0, 0, 1 });
            au.Write(unit);
        }

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>Access units of H.264, Annex B, recorded to an MP4 file, each as long as till the next.</summary>
    public sealed class Mp4Recorder : IDisposable
    {
        private readonly Stream _file;
        private readonly IMp4Builder _builder;
        private readonly H264Track _track = new H264Track(90000, 3000);
        private byte[] _last;
        private uint _lastTimestamp;

        public Mp4Recorder(string path)
        {
            _file = new BufferedStream(File.Create(path));
            _builder = new Mp4Builder(new SingleStreamOutput(_file));
            _builder.AddTrack(_track);
        }

        public void Add(byte[] au, int length, uint timestamp)
        {
            lock (_builder)
            {
                if (_last != null)
                    _builder.ProcessAnnexBTrackSample(_track.TrackID, _last, (int)(timestamp - _lastTimestamp));
                _last = au.AsSpan(0, length).ToArray();
                _lastTimestamp = timestamp;
            }
        }

        public void Dispose()
        {
            lock (_builder)
            {
                if (_last != null)
                    _builder.ProcessAnnexBTrackSample(_track.TrackID, _last, 3000);
                _builder.FinalizeMedia();
                _file.Dispose();
                _last = null;
            }
        }
    }
}
