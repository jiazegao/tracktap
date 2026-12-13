using TrackTap.Core.Tagging;

namespace TrackTap.Tests;

public class CoverArtTests
{
    [Fact]
    public void ACatalogueSizedJpegIsScaledTo600Pixels()
    {
        byte[] original = TestImages.Jpeg(800, 800);

        var cover = CoverArt.Prepare(original)!;

        Assert.True(cover.Reencoded);
        Assert.Equal((600, 600), (cover.Width, cover.Height));
        Assert.InRange(cover.Bytes.Length, 1, CoverArt.MaxBytes);
        var info = CoverArt.Inspect(cover.Bytes);
        Assert.Equal(("jpeg", 600, 600, false), (info.Format, info.Width, info.Height, info.Progressive));
        Assert.StartsWith("jpeg 800x800", cover.Source);
    }

    [Fact]
    public void ASmallBaselineJpegIsKeptAsItIs()
    {
        byte[] original = TestImages.Jpeg(300, 300);

        var cover = CoverArt.Prepare(original)!;

        Assert.False(cover.Reencoded);
        Assert.Same(original, cover.Bytes);
        Assert.Equal((300, 300), (cover.Width, cover.Height));
    }

    [Fact]
    public void APngBecomesAJpegOfTheSameSize()
    {
        var cover = CoverArt.Prepare(TestImages.Png(300, 300))!;

        Assert.True(cover.Reencoded);
        Assert.Equal(("jpeg", 300, 300), (CoverArt.Inspect(cover.Bytes).Format, cover.Width, cover.Height));
        Assert.StartsWith("png 300x300", cover.Source);
    }

    [Fact]
    public void TransparencyBecomesWhite()
    {
        // The left half is fully transparent.
        var cover = CoverArt.Prepare(TestImages.Png(64, 64, alpha: true))!;

        var (_, _, pixel) = TestImages.Decode(cover.Bytes, 5, 32);
        Assert.All(pixel, channel => Assert.InRange(channel, (byte)245, (byte)255));
    }

    [Fact]
    public void ANoisyPictureIsKeptNearTheSizeLimit()
    {
        var cover = CoverArt.Prepare(TestImages.Jpeg(1000, 1000, noise: true))!;

        Assert.True(cover.Width <= CoverArt.MaxSide);
        Assert.InRange(cover.Bytes.Length, 1, CoverArt.MaxBytes);
    }

    [Fact]
    public void AProgressiveJpegIsRecognised()
    {
        byte[] jpeg = TestImages.Jpeg(64, 48);
        int at = 2;
        while (jpeg[at + 1] != 0xC0) at += 2 + ((jpeg[at + 2] << 8) | jpeg[at + 3]); // walk the segments to SOF0
        jpeg[at + 1] = 0xC2; // the same picture, marked as progressive

        var info = CoverArt.Inspect(jpeg);

        Assert.Equal(("jpeg", 64, 48, true), (info.Format, info.Width, info.Height, info.Progressive));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 })]
    public void SomethingThatIsNotAPictureGivesNoCover(byte[] bytes) => Assert.Null(CoverArt.Prepare(bytes));
}
