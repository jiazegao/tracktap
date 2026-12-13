// Writes the exe's icon, src/TrackTap.App/TrackTap.ico: the app's emblem (AppIcons.Emblem) in red at the sizes Windows
// asks an icon for. Run it from the repo root after changing the emblem: dotnet run tools/MakeIcon.cs
// The sizes below 256 are 32-bit bitmaps with a transparency mask, as every reader expects; 256 is a PNG.

#:property TargetFramework=net10.0-windows10.0.19041.0
#:property UseWPF=true
#:property PublishAot=false
#:project ../src/TrackTap.App/TrackTap.App.csproj

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrackTap.App;

int[] sizes = [16, 20, 24, 32, 40, 48, 64, 256];
string output = args.Length > 0 ? args[0] : Path.Combine("src", "TrackTap.App", "TrackTap.ico");
if (args.Length == 0 && !Directory.Exists(Path.GetDirectoryName(output)))
{
    Console.Error.WriteLine("Run this from the repo root, or give the .ico's path.");
    return 1;
}

// WPF draws only on an STA thread.
byte[]? icon = null;
var thread = new Thread(() =>
{
    var emblem = AppIcons.Emblem(AppIcons.ColorOf(IconState.Recording));
    icon = Icon(sizes.Select(size => (size, size == 256 ? Png(Render(emblem, size)) : Dib(Render(emblem, size)))).ToList());
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
File.WriteAllBytes(output, icon!);
Console.WriteLine($"Wrote {output}: {string.Join(", ", sizes)} px, {icon!.Length:N0} bytes.");
return 0;

static BitmapSource Render(Drawing emblem, int size)
{
    var visual = new DrawingVisual();
    using (var dc = visual.RenderOpen())
    {
        dc.PushTransform(new ScaleTransform(size / 32.0, size / 32.0));
        dc.DrawDrawing(emblem);
        dc.Pop();
    }
    var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    // Icons hold straight (not premultiplied) alpha.
    return new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
}

static byte[] Png(BitmapSource image)
{
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(image));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return stream.ToArray();
}

// A BITMAPINFOHEADER, the pixels bottom-up, then the AND mask (1 = transparent), each row padded to 4 bytes.
static byte[] Dib(BitmapSource image)
{
    int size = image.PixelWidth, stride = size * 4, maskStride = (size + 31) / 32 * 4;
    var pixels = new byte[stride * size];
    image.CopyPixels(pixels, stride, 0);
    using var stream = new MemoryStream();
    using var w = new BinaryWriter(stream);
    w.Write(40);
    w.Write(size);
    w.Write(size * 2); // the colour image and the mask, stacked
    w.Write((short)1);
    w.Write((short)32);
    w.Write(0); // BI_RGB
    w.Write(stride * size + maskStride * size);
    w.Write(0);
    w.Write(0);
    w.Write(0);
    w.Write(0);
    for (int y = size - 1; y >= 0; y--) w.Write(pixels, y * stride, stride);
    for (int y = size - 1; y >= 0; y--)
    {
        var row = new byte[maskStride];
        for (int x = 0; x < size; x++)
            if (pixels[y * stride + x * 4 + 3] == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
        w.Write(row);
    }
    return stream.ToArray();
}

// ICONDIR, one ICONDIRENTRY per image, then the images.
static byte[] Icon(List<(int Size, byte[] Data)> images)
{
    using var stream = new MemoryStream();
    using var w = new BinaryWriter(stream);
    w.Write((short)0);
    w.Write((short)1);
    w.Write((short)images.Count);
    int offset = 6 + 16 * images.Count;
    foreach (var (size, data) in images)
    {
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((short)1);
        w.Write((short)32);
        w.Write(data.Length);
        w.Write(offset);
        offset += data.Length;
    }
    foreach (var (_, data) in images) w.Write(data);
    return stream.ToArray();
}
