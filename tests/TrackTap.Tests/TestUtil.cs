using System.Buffers.Binary;
using TrackTap.Core.Capture;

namespace TrackTap.Tests;

/// <summary>A fresh folder under %TEMP%, deleted afterwards.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tracktap-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the OS to clean up.
        }
    }
}

internal static class Pcm
{
    /// <summary>Interleaved 16-bit stereo frames, every frame (left, right).</summary>
    public static byte[] Constant(int frames, short left, short right)
    {
        var bytes = new byte[frames * CaptureFormat.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4), left);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4 + 2), right);
        }
        return bytes;
    }

    /// <summary>Frames whose left sample encodes their position, so reads can be checked: left = frame mod 30000, right = −left.</summary>
    public static byte[] Positions(long firstFrame, int frames)
    {
        var bytes = new byte[frames * CaptureFormat.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            short value = PositionValue(firstFrame + i);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4), value);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4 + 2), (short)-value);
        }
        return bytes;
    }

    public static short PositionValue(long frame) => (short)(frame % 30000);
}

internal static class Packets
{
    /// <summary>A 10 ms packet (441 frames) of stream <paramref name="stream"/>, stamped as if the stream ran without gaps from <paramref name="startHns"/>.</summary>
    public static CapturePacket Make(int stream, long index, long startHns, int frames = 441, PacketFlags flags = PacketFlags.None, long extraDelayHns = 0) =>
        new(stream, index, index * 441, frames, flags, (ulong)(index * 441), startHns + index * 100_000 + extraDelayHns, startHns + index * 100_000 + extraDelayHns + 100_000);
}

internal static class Wait
{
    public static void Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("The condition didn't come true in time.");
            Thread.Sleep(5);
        }
    }
}
