using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrackTap.Core.Mp3;

/// <summary>
/// The part of LAME 3.100's C API (lame.h) the encoder uses. The DLL is the 64-bit build NuGet's NAudio.Lame package
/// carries; the project copies it next to the assemblies.
/// </summary>
internal static unsafe partial class LameNative
{
    public const string Library = "libmp3lame.64.dll";

    /// <summary>vbr_mode: constant bitrate.</summary>
    public const int VbrOff = 0;

    /// <summary>vbr_mode: vbr_mtrh, which is LAME's vbr_default and what the command line's -V uses.</summary>
    public const int VbrDefault = 4;

    /// <summary>MPEG_mode: joint stereo.</summary>
    public const int JointStereo = 1;

    [LibraryImport(Library, EntryPoint = "lame_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial LameHandle Init();

    [LibraryImport(Library, EntryPoint = "lame_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Close(IntPtr lame);

    [LibraryImport(Library, EntryPoint = "lame_set_in_samplerate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetInSampleRate(LameHandle lame, int rate);

    [LibraryImport(Library, EntryPoint = "lame_set_out_samplerate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetOutSampleRate(LameHandle lame, int rate);

    [LibraryImport(Library, EntryPoint = "lame_set_num_channels")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetNumChannels(LameHandle lame, int channels);

    [LibraryImport(Library, EntryPoint = "lame_set_mode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetMode(LameHandle lame, int mode);

    [LibraryImport(Library, EntryPoint = "lame_set_quality")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetQuality(LameHandle lame, int quality);

    /// <summary>Multiplies the samples by <paramref name="scale"/> before encoding them; 1 is LAME's default.</summary>
    [LibraryImport(Library, EntryPoint = "lame_set_scale")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetScale(LameHandle lame, float scale);

    [LibraryImport(Library, EntryPoint = "lame_set_brate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetBitrate(LameHandle lame, int kbps);

    [LibraryImport(Library, EntryPoint = "lame_set_VBR")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetVbr(LameHandle lame, int mode);

    [LibraryImport(Library, EntryPoint = "lame_set_VBR_quality")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetVbrQuality(LameHandle lame, float quality);

    [LibraryImport(Library, EntryPoint = "lame_set_bWriteVbrTag")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetWriteVbrTag(LameHandle lame, int write);

    [LibraryImport(Library, EntryPoint = "lame_set_write_id3tag_automatic")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void SetWriteId3TagAutomatic(LameHandle lame, int write);

    [LibraryImport(Library, EntryPoint = "lame_init_params")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int InitParams(LameHandle lame);

    /// <returns>Bytes written to <paramref name="mp3"/>, or a negative error code.</returns>
    [LibraryImport(Library, EntryPoint = "lame_encode_buffer_interleaved")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int EncodeInterleaved(LameHandle lame, short* pcm, int framesPerChannel, byte* mp3, int mp3Size);

    [LibraryImport(Library, EntryPoint = "lame_encode_flush")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Flush(LameHandle lame, byte* mp3, int mp3Size);

    /// <summary>The finished LAME tag frame, which replaces the empty frame LAME put at the start of the stream.</summary>
    /// <returns>Bytes copied, or the size needed if that is more than <paramref name="size"/>; 0 if there is no tag.</returns>
    [LibraryImport(Library, EntryPoint = "lame_get_lametag_frame")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint GetLameTagFrame(LameHandle lame, byte* buffer, nuint size);

    [LibraryImport(Library, EntryPoint = "lame_get_encoder_delay")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetEncoderDelay(LameHandle lame);

    /// <summary>Samples LAME added at the end; known only after <see cref="Flush"/>.</summary>
    [LibraryImport(Library, EntryPoint = "lame_get_encoder_padding")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetEncoderPadding(LameHandle lame);

    [LibraryImport(Library, EntryPoint = "lame_get_frameNum")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetFrameCount(LameHandle lame);

    [LibraryImport(Library, EntryPoint = "get_lame_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr GetVersion();
}

/// <summary>A lame_global_flags pointer, closed with lame_close.</summary>
internal sealed class LameHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public LameHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle() => LameNative.Close(handle) == 0;
}
