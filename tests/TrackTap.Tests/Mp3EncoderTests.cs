using TrackTap.Core.Mp3;
using TrackTap.Core.Segmenting;

namespace TrackTap.Tests;

public class Mp3EncoderTests
{
    [Fact]
    public void UsesLame3100() => Assert.Equal("3.100", Mp3Encoder.LameVersion);

    [Theory]
    [InlineData(44100 * 3)]
    [InlineData(44100 * 3 + 577)]
    [InlineData(1000)]
    public void ConstantBitrateStreamRecordsTheExactLength(int frames)
    {
        using var output = new MemoryStream();
        var result = Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(frames)), [new FrameRange(0, frames)], output, Mp3Settings.Default);
        var info = Mp3Info.Read(output.ToArray());

        Assert.Equal(frames, result.Frames);
        Assert.Equal(output.Length, result.Bytes);
        Assert.True(result.HasLameTag);
        Assert.Equal("Info", info.InfoTag);
        Assert.Equal("LAME3.100", info.Encoder);
        Assert.Equal(44100, info.SampleRate);
        Assert.Equal(128, info.MinKbps);
        Assert.Equal(128, info.MaxKbps);
        Assert.False(info.AnyMono);
        Assert.Equal(0, info.TrailingBytes);
        Assert.Equal(info.AudioFrames, info.TagFrames);
        Assert.Equal(result.MpegFrames, info.AudioFrames);
        Assert.Equal(576, info.EncoderDelay);
        Assert.Equal(result.EncoderDelay, info.EncoderDelay);
        Assert.Equal(result.Padding, info.Padding);
        // The gapless check: frames × 1152 − delay − padding is the input's length, to the sample.
        Assert.Equal(frames, info.Samples);
    }

    [Fact]
    public void VbrStreamHasAXingFrameAndTheExactLength()
    {
        int frames = 44100 * 4 + 123;
        // A tone that changes pitch, so VBR has something to vary.
        var samples = Signal.Tone(frames / 2, 440).Concat(Signal.Tone(frames - frames / 2, 5000, 0.5)).ToArray();
        using var output = new MemoryStream();
        var result = Mp3Encoder.Encode(new MemoryAudioSource(samples), [new FrameRange(0, frames)], output, Mp3Settings.Vbr(5));
        var info = Mp3Info.Read(output.ToArray());

        Assert.Equal("Xing", info.InfoTag);
        Assert.Equal("LAME3.100", info.Encoder);
        Assert.True(info.MinKbps < info.MaxKbps, $"VBR used only {info.MinKbps} kbps");
        Assert.Equal(info.AudioFrames, info.TagFrames);
        Assert.Equal(frames, info.Samples);
        Assert.Equal(frames, result.Frames);
    }

    [Fact]
    public void PartsAreEncodedBackToBack()
    {
        var source = new MemoryAudioSource(Signal.Tone(44100 * 3));
        using var output = new MemoryStream();
        var result = Mp3Encoder.Encode(source, [new FrameRange(1000, 20000), new FrameRange(50000, 90000)], output, Mp3Settings.Default);

        Assert.Equal(19000 + 40000, result.Frames);
        Assert.Equal(19000 + 40000, Mp3Info.Read(output.ToArray()).Samples);
    }

    [Fact]
    public void AudioEndingBeforeThePartIsAnError()
    {
        var source = new MemoryAudioSource(Signal.Tone(10000));
        using var output = new MemoryStream();
        Assert.Throws<EndOfStreamException>(() => Mp3Encoder.Encode(source, [new FrameRange(0, 20000)], output, Mp3Settings.Default));
    }

    [Theory]
    [InlineData(127)]
    [InlineData(0)]
    public void RejectsBitratesMp3DoesNotHave(int kbps)
    {
        using var output = new MemoryStream();
        Assert.Throws<ArgumentException>(() => Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(100)), [new FrameRange(0, 100)], output, Mp3Settings.Cbr(kbps)));
    }

    [Fact]
    public void A128kbpsMinuteIsAbout096MB()
    {
        using var output = new MemoryStream();
        var result = Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(44100 * 60)), [new FrameRange(0, 44100 * 60)], output, Mp3Settings.Default);
        Assert.InRange(result.Bytes / 1e6, 0.95, 0.97);
        Assert.InRange(result.Kbps, 127.5, 128.5);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    public void SongsComeOutAsMuchQuieterAsAsked(int quieterDb)
    {
        int frames = 44100 * 2 + 31;
        const double amplitude = 0.9;
        double recordedDb = 20 * Math.Log10(amplitude / Math.Sqrt(2));
        foreach (var encoding in new[] { Mp3Settings.Cbr(320), Mp3Settings.Vbr(2) })
        {
            using var output = new MemoryStream();
            Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(frames, 1000, amplitude)), [new FrameRange(0, frames)], output, encoding with { QuieterDb = quieterDb });

            Assert.Equal(recordedDb - quieterDb, Mp3Decoder.LeftLevelDb(output.ToArray()), 0.05);
            // Only the volume changes: the song is still exactly as long as the recording.
            Assert.Equal(frames, Mp3Info.Read(output.ToArray()).Samples);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(13)]
    public void RejectsVolumesOutsideTheRange(int quieterDb)
    {
        using var output = new MemoryStream();
        Assert.Throws<ArgumentException>(() => Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(100)), [new FrameRange(0, 100)], output,
            Mp3Settings.Default with { QuieterDb = quieterDb }));
    }
}

public class Mp3PresetsTests
{
    [Fact]
    public void ThePresetsRunFromSmallToMp3sMaximum()
    {
        Assert.Equal(["small", "standard", "efficient", "high", "high-constant", "very-high", "maximum"], Mp3Presets.All.Select(p => p.Id));
        Assert.Equal([100, 128, 130, 190, 192, 245, 320], Mp3Presets.All.Select(p => p.Settings.ApproximateKbps));
        Assert.All(Mp3Presets.All, p => p.Settings.Validate());
        Assert.True(Mp3Presets.Standard.Settings.SameEncoding(Mp3Settings.Default));
    }

    [Fact]
    public void PresetsAreFoundByNameOrBySettings()
    {
        Assert.Equal("high", Mp3Presets.Find("HIGH")?.Id);
        Assert.Null(Mp3Presets.Find("ultra"));
        Assert.Equal("standard", Mp3Presets.Matching(Mp3Settings.Cbr(128))?.Id);
        Assert.Equal("high", Mp3Presets.Matching(Mp3Settings.Vbr(2))?.Id);
        // The setting the mode doesn't use doesn't matter.
        Assert.Equal("standard", Mp3Presets.Matching(Mp3Settings.Cbr(128) with { VbrQuality = 2 })?.Id);
        Assert.Null(Mp3Presets.Matching(Mp3Settings.Cbr(160)));
        Assert.Null(Mp3Presets.Matching(Mp3Settings.Cbr(128) with { Quality = 0 }));
    }

    [Fact]
    public void AnyPresetCanBeQuieterAndSaysSo()
    {
        var quieter = Mp3Settings.Cbr(320) with { QuieterDb = 6 };
        Assert.Equal("maximum", Mp3Presets.Matching(quieter)?.Id);
        Assert.Equal("320 kbps constant, 6 dB quieter", quieter.Describe());
        Assert.Equal("CBR 320 kbps, -q 2, 6 dB quieter", quieter.ToString());
        Assert.Equal("VBR -V 2, about 190 kbps, 3 dB quieter", (Mp3Settings.Vbr(2) with { QuieterDb = 3 }).Describe());
    }

    [Theory]
    [InlineData(false, 128, 128, 0.96, "128 kbps constant")]
    [InlineData(false, 320, 320, 2.4, "320 kbps constant")]
    [InlineData(true, 0, 245, 1.8375, "VBR -V 0, about 245 kbps")]
    [InlineData(true, 9, 65, 0.4875, "VBR -V 9, about 65 kbps")]
    public void SizesAndWordsFollowTheBitrate(bool vbr, int value, int kbps, double megabytesPerMinute, string words)
    {
        var settings = vbr ? Mp3Settings.Vbr(value) : Mp3Settings.Cbr(value);
        Assert.Equal(kbps, settings.ApproximateKbps);
        Assert.Equal(megabytesPerMinute, settings.MegabytesPerMinute, 6);
        Assert.Equal(words, settings.Describe());
    }

    [Fact]
    public void EveryPresetEncodesTheExactLength()
    {
        int frames = 44100 * 2 + 31;
        foreach (var preset in Mp3Presets.All)
        {
            using var output = new MemoryStream();
            Mp3Encoder.Encode(new MemoryAudioSource(Signal.Tone(frames, 3000, 0.4)), [new FrameRange(0, frames)], output, preset.Settings);
            var info = Mp3Info.Read(output.ToArray());
            Assert.Equal(frames, info.Samples);
            Assert.Equal(preset.Settings.Mode == Mp3Mode.ConstantBitrate ? "Info" : "Xing", info.InfoTag);
            if (preset.Settings.Mode == Mp3Mode.ConstantBitrate) Assert.Equal(preset.Settings.Bitrate, info.MaxKbps);
        }
    }
}
