using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;
using TrackTap.Core.Storage;

namespace TrackTap.Cli;

/// <summary>Encodes a 44.1 kHz 16-bit stereo WAV with the engine's encoder, for checks against other encoders.</summary>
public static class EncodeCommand
{
    public static int Run(Args a)
    {
        string input = a.Require("wav");
        string output = a.Get("out") ?? Path.ChangeExtension(input, ".mp3");
        var settings = ExportArgs.EncoderFrom(a);
        using var audio = new WavAudioSource(input);
        using var file = File.Create(output);
        var result = Mp3Encoder.Encode(audio, [new FrameRange(0, audio.EndFrame)], file, settings);
        Console.WriteLine($"{output}: {result.Frames} frames ({result.Seconds:F2} s), {result.Bytes} bytes, {result.Kbps:F1} kbps, " +
                          $"{result.MpegFrames} MPEG frames, delay {result.EncoderDelay}, padding {result.Padding} ({ExportArgs.Name(settings)}, LAME {Mp3Encoder.LameVersion})");
        return 0;
    }
}
