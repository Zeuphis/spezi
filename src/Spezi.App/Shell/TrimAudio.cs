using NAudio.Wave;
using Spezi.Core;
using Spezi.Core.Trim;

namespace Spezi.App;

// Preview sound: all lanes of the clip mixed with the current mutes and volumes. The picture comes from Windows' player.
sealed class TrimAudio : IWaveProvider, IDisposable
{
    readonly object _gate = new();
    readonly List<PcmTrack> _tracks = [];
    readonly WasapiOut _output;
    short[] _buffer = [];
    float[] _mix = [];
    volatile float[] _gains;
    bool _disposed;

    public WaveFormat WaveFormat { get; } = new(PcmTrack.Rate, 16, 2);

    public TrimAudio(string path, ClipTracks tracks, IEnumerable<double> gains)
    {
        _gains = [.. gains.Select(g => (float)g)];
        try
        {
            foreach (var lane in tracks.Lanes) _tracks.Add(new PcmTrack(path, lane.Ordinal));
            _output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 80);
            _output.Init(this);
        }
        catch { foreach (var track in _tracks) track.Dispose(); _output?.Dispose(); throw; }
    }

    public void SetGains(IEnumerable<double> gains) => _gains = [.. gains.Select(g => (float)g)];

    // Clip time that is audible about now.
    public long Position { get { lock (_gate) return _tracks.Count == 0 ? 0 : (long)(_tracks[0].Position * (double)TimeSpan.TicksPerSecond / PcmTrack.Rate) - 80 * TimeSpan.TicksPerMillisecond; } }

    public void Seek(long time) { lock (_gate) { if (_disposed) return; foreach (var track in _tracks) track.Seek(time); } }
    public void Play() => _output.Play();
    public void Pause() { if (_output.PlaybackState == PlaybackState.Playing) _output.Pause(); }

    public int Read(byte[] target, int offset, int count)
    {
        var samples = count / 2;
        if (_buffer.Length < samples) { _buffer = new short[samples]; _mix = new float[samples]; }
        Array.Clear(_mix, 0, samples);
        lock (_gate)
        {
            if (_disposed) return 0;
            var gains = _gains;
            for (var i = 0; i < _tracks.Count; i++)
            {
                _tracks[i].Read(_buffer.AsSpan(0, samples));
                if (gains[i] == 0) continue;
                for (var s = 0; s < samples; s++) _mix[s] += _buffer[s] * gains[i];
            }
        }
        for (var s = 0; s < samples; s++)
        {
            var value = (short)Math.Clamp(_mix[s], short.MinValue, short.MaxValue);
            target[offset + s * 2] = (byte)value;
            target[offset + s * 2 + 1] = (byte)(value >> 8);
        }
        return samples * 2;
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        try { _output.Dispose(); } catch (Exception ex) { AppLog.Error("Preview sound could not be closed.", ex); }
        foreach (var track in _tracks) track.Dispose();
    }
}
