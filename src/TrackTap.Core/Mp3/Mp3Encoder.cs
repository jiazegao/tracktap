using System.Runtime.InteropServices;
using TrackTap.Core.Capture;
using TrackTap.Core.Segmenting;

namespace TrackTap.Core.Mp3;

/// <summary>What an encode produced.</summary>
/// <param name="Frames">PCM frames (samples per channel) encoded.</param>
/// <param name="MpegFrames">MP3 frames of audio, not counting the LAME tag frame.</param>
/// <param name="EncoderDelay">Samples of delay at the start, as the LAME tag records it.</param>
/// <param name="Padding">Samples added at the end, as the LAME tag records it.</param>
public sealed record Mp3EncodeResult(long Frames, long Bytes, int MpegFrames, int EncoderDelay, int Padding, bool HasLameTag)
{
    public double Seconds => Frames / (double)CaptureFormat.SampleRate;

    public double Kbps => Seconds > 0 ? Bytes * 8 / Seconds / 1000 : 0;
}

/// <summary>
/// Encodes captured PCM to MP3 with LAME (docs/architecture.md, "Encoder"). The stream starts with LAME's Info/Xing frame,
/// whose LAME extension records the encoder delay and padding, so players that read it play exactly the input's
/// samples. No ID3 tag is written here; <see cref="Tagging.Mp3Tagger"/> adds it afterwards.
/// </summary>
public static unsafe class Mp3Encoder
{
    /// <summary>Frames read and encoded at a time: 64 KB of PCM, below the large-object heap.</summary>
    private const int BlockFrames = 16384;

    private static readonly Lazy<string> Version = new(() => Marshal.PtrToStringAnsi(LameNative.GetVersion()) ?? "unknown");

    /// <summary>The LAME library's version, such as "3.100". Throws <see cref="DllNotFoundException"/> if the DLL is missing.</summary>
    public static string LameVersion => Version.Value;

    /// <summary>
    /// Encodes <paramref name="parts"/> of <paramref name="audio"/> back to back into <paramref name="output"/>, which
    /// must be seekable so the LAME tag can be written over the stream's first frame at the end.
    /// </summary>
    public static Mp3EncodeResult Encode(IAudioSource audio, IReadOnlyList<FrameRange> parts, Stream output, Mp3Settings settings, CancellationToken cancel = default)
    {
        settings.Validate();
        if (!output.CanSeek || !output.CanWrite) throw new ArgumentException("The output must be writable and seekable.", nameof(output));

        using var lame = LameNative.Init();
        if (lame.IsInvalid) throw new InvalidOperationException("lame_init failed.");
        Check(LameNative.SetInSampleRate(lame, CaptureFormat.SampleRate), "lame_set_in_samplerate");
        Check(LameNative.SetOutSampleRate(lame, CaptureFormat.SampleRate), "lame_set_out_samplerate");
        Check(LameNative.SetNumChannels(lame, CaptureFormat.Channels), "lame_set_num_channels");
        Check(LameNative.SetMode(lame, LameNative.JointStereo), "lame_set_mode");
        Check(LameNative.SetQuality(lame, settings.Quality), "lame_set_quality");
        if (settings.QuieterDb > 0) Check(LameNative.SetScale(lame, (float)Math.Pow(10, -settings.QuieterDb / 20.0)), "lame_set_scale");
        if (settings.Mode == Mp3Mode.ConstantBitrate)
        {
            Check(LameNative.SetVbr(lame, LameNative.VbrOff), "lame_set_VBR");
            Check(LameNative.SetBitrate(lame, settings.Bitrate), "lame_set_brate");
        }
        else
        {
            Check(LameNative.SetVbr(lame, LameNative.VbrDefault), "lame_set_VBR");
            Check(LameNative.SetVbrQuality(lame, settings.VbrQuality), "lame_set_VBR_quality");
        }
        Check(LameNative.SetWriteVbrTag(lame, 1), "lame_set_bWriteVbrTag");
        LameNative.SetWriteId3TagAutomatic(lame, 0);
        Check(LameNative.InitParams(lame), "lame_init_params");

        long start = output.Position;
        var pcm = new short[BlockFrames * CaptureFormat.Channels];
        // lame.h: the worst case is 1.25 × samples + 7200 bytes.
        var mp3 = new byte[BlockFrames * 5 / 4 + 7200];
        long frames = 0, bytes = 0;
        fixed (short* pcmPointer = pcm)
        fixed (byte* mp3Pointer = mp3)
        {
            foreach (var part in parts)
            {
                for (long f = part.Start; f < part.End;)
                {
                    cancel.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(BlockFrames, part.End - f);
                    int got = audio.Read(f, pcm.AsSpan(0, want * CaptureFormat.Channels));
                    if (got <= 0) throw new EndOfStreamException($"The audio ends at frame {f}, before the part's end at {part.End}.");
                    int n = LameNative.EncodeInterleaved(lame, pcmPointer, got, mp3Pointer, mp3.Length);
                    if (n < 0) throw new InvalidOperationException($"lame_encode_buffer_interleaved failed ({n}).");
                    output.Write(mp3, 0, n);
                    bytes += n;
                    f += got;
                    frames += got;
                }
            }
            int flushed = LameNative.Flush(lame, mp3Pointer, mp3.Length);
            if (flushed < 0) throw new InvalidOperationException($"lame_encode_flush failed ({flushed}).");
            output.Write(mp3, 0, flushed);
            bytes += flushed;
        }

        // LAME began the stream with an empty frame; now that it knows the length, delay and padding, it gives the
        // real Info/Xing frame to put in its place.
        var tag = new byte[2880];
        nuint size;
        fixed (byte* tagPointer = tag) size = LameNative.GetLameTagFrame(lame, tagPointer, (nuint)tag.Length);
        if (size > (nuint)tag.Length) throw new InvalidOperationException($"The LAME tag frame needs {size} bytes.");
        if (size > 0)
        {
            long end = output.Position;
            output.Position = start;
            output.Write(tag, 0, (int)size);
            output.Position = end;
        }
        output.Flush();
        return new Mp3EncodeResult(frames, bytes, LameNative.GetFrameCount(lame), LameNative.GetEncoderDelay(lame),
            LameNative.GetEncoderPadding(lame), size > 0);
    }

    private static void Check(int result, string call)
    {
        if (result < 0) throw new InvalidOperationException($"{call} failed ({result}).");
    }
}
