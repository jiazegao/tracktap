using System.Runtime.InteropServices;
using TrackTap.Core.Capture;

namespace TrackTap.Core.Storage;

/// <summary>One chunk of a session's audio: a WAV file and its packet index.</summary>
public sealed record ChunkFile(string WavPath, string IndexPath, long FirstFrame, long Frames, long DataOffset)
{
    public long EndFrame => FirstFrame + Frames;
}

/// <summary>
/// Reads a recording session's audio by session frame, across chunk files. Works on a session that is still
/// being written (call <see cref="Refresh"/> to see new audio) or that ended in a crash: each chunk's length comes
/// from its file size.
/// </summary>
public sealed class RecordingReader : IDisposable
{
    private readonly List<ChunkFile> _chunks = [];
    private readonly Dictionary<int, Microsoft.Win32.SafeHandles.SafeFileHandle> _open = [];

    private RecordingReader(string directory)
    {
        Directory = directory;
    }

    public string Directory { get; }

    public IReadOnlyList<ChunkFile> Chunks => _chunks;

    public long FirstFrame => _chunks.Count == 0 ? 0 : _chunks[0].FirstFrame;

    public long EndFrame => _chunks.Count == 0 ? 0 : _chunks[^1].EndFrame;

    public static RecordingReader Open(string sessionDirectory)
    {
        var reader = new RecordingReader(sessionDirectory);
        reader.Refresh();
        return reader;
    }

    /// <summary>Picks up audio written since the last call: the last chunk's new length, and new chunks.</summary>
    public void Refresh()
    {
        var files = System.IO.Directory.GetFiles(Directory, "chunk-*.wav").Order(StringComparer.Ordinal).ToList();
        // Chunks before the last known one are finished; only the last one and any new ones can have changed.
        for (int i = Math.Max(0, _chunks.Count - 1); i < files.Count; i++)
        {
            string wav = files[i];
            string index = Path.ChangeExtension(wav, ".idx");
            // A chunk the writer has only just created may not have its headers yet; it is picked up next time.
            if (i >= _chunks.Count && (new FileInfo(wav).Length < WavFile.CanonicalHeaderBytes
                                       || (File.Exists(index) && new FileInfo(index).Length < PacketIndexFormat.HeaderBytes))) break;
            var info = WavFile.Read(wav, trustFileLength: true);
            if (!info.IsCaptureFormat) throw new InvalidDataException($"{wav} isn't 44.1 kHz 16-bit stereo PCM.");
            long first = i < _chunks.Count ? _chunks[i].FirstFrame
                       : File.Exists(index) ? PacketIndexReader.ReadFirstSessionFrame(index)
                       : i == 0 ? 0 : _chunks[i - 1].EndFrame;
            var chunk = new ChunkFile(wav, index, first, info.Frames, info.DataOffset);
            if (i < _chunks.Count) _chunks[i] = chunk;
            else _chunks.Add(chunk);
        }
    }

    /// <summary>Reads interleaved samples starting at <paramref name="firstFrame"/> into <paramref name="dest"/>.</summary>
    /// <returns>The number of frames read; fewer than asked for at the end of the recording.</returns>
    public int Read(long firstFrame, Span<short> dest)
    {
        int wanted = dest.Length / CaptureFormat.Channels;
        int done = 0;
        while (done < wanted)
        {
            long frame = firstFrame + done;
            int c = FindChunk(frame);
            if (c < 0) break;
            var chunk = _chunks[c];
            int n = (int)Math.Min(wanted - done, chunk.EndFrame - frame);
            var bytes = MemoryMarshal.AsBytes(dest.Slice(done * CaptureFormat.Channels, n * CaptureFormat.Channels));
            long offset = chunk.DataOffset + (frame - chunk.FirstFrame) * CaptureFormat.BlockAlign;
            // RandomAccess reads at an offset without relying on a cached file length, so a chunk that is still
            // being written reads correctly up to what has been flushed.
            int got = 0;
            while (got < bytes.Length)
            {
                int read = RandomAccess.Read(Handle(c), bytes[got..], offset + got);
                if (read == 0) break;
                got += read;
            }
            done += got / CaptureFormat.BlockAlign;
            if (got < bytes.Length) break;
        }
        return done;
    }

    /// <summary>Every packet record of every chunk, in session-frame order.</summary>
    public IEnumerable<PacketRecord> ReadPackets()
    {
        foreach (var chunk in _chunks)
        {
            if (!File.Exists(chunk.IndexPath)) continue;
            foreach (var record in PacketIndexReader.ReadAll(chunk.IndexPath))
                yield return record;
        }
    }

    private int FindChunk(long frame)
    {
        int lo = 0, hi = _chunks.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            var chunk = _chunks[mid];
            if (frame < chunk.FirstFrame) hi = mid - 1;
            else if (frame >= chunk.EndFrame) lo = mid + 1;
            else return mid;
        }
        return -1;
    }

    private Microsoft.Win32.SafeHandles.SafeFileHandle Handle(int chunk)
    {
        if (!_open.TryGetValue(chunk, out var handle))
        {
            handle = File.OpenHandle(_chunks[chunk].WavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _open[chunk] = handle;
        }
        return handle;
    }

    public void Dispose()
    {
        foreach (var handle in _open.Values) handle.Dispose();
        _open.Clear();
    }
}
