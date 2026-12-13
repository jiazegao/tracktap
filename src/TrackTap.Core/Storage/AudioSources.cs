using System.Diagnostics;
using System.Runtime.InteropServices;
using TrackTap.Core.Capture;
using TrackTap.Core.Segmenting;

namespace TrackTap.Core.Storage;

/// <summary>
/// A session folder's audio while it is being recorded. It looks for new audio at most every 200 ms; what the
/// writer hasn't flushed yet (up to about a second) isn't visible.
/// </summary>
public sealed class SessionAudioSource(string sessionDirectory) : IAudioSource, IDisposable
{
    private readonly RecordingReader _reader = RecordingReader.Open(sessionDirectory);
    private readonly Stopwatch _sinceRefresh = Stopwatch.StartNew();

    public long EndFrame
    {
        get
        {
            RefreshIfStale();
            return _reader.EndFrame;
        }
    }

    public int Read(long frame, Span<short> dest)
    {
        if (frame + dest.Length / CaptureFormat.Channels > _reader.EndFrame) RefreshIfStale();
        return _reader.Read(frame, dest);
    }

    private void RefreshIfStale()
    {
        if (_sinceRefresh.ElapsedMilliseconds < 200) return;
        _reader.Refresh();
        _sinceRefresh.Restart();
    }

    public void Dispose() => _reader.Dispose();
}

/// <summary>One whole WAV file as session frames from 0.</summary>
public sealed class WavAudioSource : IAudioSource, IDisposable
{
    private readonly WavInfo _info;
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;

    public WavAudioSource(string path)
    {
        _info = WavFile.Read(path);
        if (!_info.IsCaptureFormat) throw new InvalidDataException($"{path} isn't 44.1 kHz 16-bit stereo PCM.");
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    public long EndFrame => _info.Frames;

    public int Read(long frame, Span<short> dest)
    {
        if (frame < 0 || frame >= _info.Frames) return 0;
        int n = (int)Math.Min(dest.Length / CaptureFormat.Channels, _info.Frames - frame);
        var bytes = MemoryMarshal.AsBytes(dest[..(n * CaptureFormat.Channels)]);
        int got = 0;
        while (got < bytes.Length)
        {
            int read = RandomAccess.Read(_handle, bytes[got..], _info.DataOffset + frame * CaptureFormat.BlockAlign + got);
            if (read == 0) break;
            got += read;
        }
        return got / CaptureFormat.BlockAlign;
    }

    public void Dispose() => _handle.Dispose();
}
