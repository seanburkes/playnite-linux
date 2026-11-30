using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Playnite.Platform.Linux;

public enum FullscreenAudioCue
{
    Navigation,
    Activation,
    Ambient,
}

/// <summary>Playback owned by one fullscreen window and called on its UI thread.</summary>
public interface IFullscreenAudioPlayer : IDisposable
{
    void Play(FullscreenAudioCue cue, byte[] wave);
    void SetVolume(double volume);
    void SetAmbientPaused(bool paused);
    void Stop(FullscreenAudioCue cue);
}

/// <summary>Optional SDL3 playback. Each stream owns its logical audio device.</summary>
public sealed class SdlAudioPlayer : IFullscreenAudioPlayer
{
    private const string Library = "libSDL3.so.0";
    private const uint AudioSubsystem = 0x10;
    private const uint DefaultPlaybackDevice = 0xffffffff;
    private readonly Dictionary<FullscreenAudioCue, Clip?> clips = [];
    private bool? initialized;
    private bool disposed;
    private float gain = 0.5f;

    public void Play(FullscreenAudioCue cue, byte[] wave)
    {
        if (disposed)
        {
            return;
        }

        if (!clips.TryGetValue(cue, out var clip) || (clip is not null && clip.Wave != wave))
        {
            clip?.Dispose();
            clips[cue] = clip = TryOpenClip(cue, wave);
        }

        if (clip is null)
        {
            return;
        }

        if (cue == FullscreenAudioCue.Ambient)
        {
            Resume(clip.Stream);
        }
        else if (Clear(clip.Stream) && Put(clip.Stream, clip.Samples, clip.Length) && Flush(clip.Stream))
        {
            Resume(clip.Stream);
        }
    }

    public void SetVolume(double volume)
    {
        gain = (float)Math.Clamp(volume, 0, 1);
        foreach (var clip in clips.Values)
        {
            if (clip is not null)
            {
                SetGain(clip.Stream, gain);
            }
        }
    }

    public void SetAmbientPaused(bool paused)
    {
        if (clips.GetValueOrDefault(FullscreenAudioCue.Ambient) is { } clip)
        {
            if (paused)
            {
                Pause(clip.Stream);
            }
            else
            {
                Resume(clip.Stream);
            }
        }
    }

    public void Stop(FullscreenAudioCue cue)
    {
        if (clips.Remove(cue, out var clip))
        {
            clip?.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var clip in clips.Values)
        {
            clip?.Dispose();
        }
        clips.Clear();
        if (initialized == true)
        {
            Quit(AudioSubsystem);
        }
    }

    private Clip? TryOpenClip(FullscreenAudioCue cue, byte[] wave)
    {
        try
        {
            initialized ??= Init(AudioSubsystem);
            if (initialized != true || !IsUncompressedWave(wave))
            {
                return null;
            }

            var input = GCHandle.Alloc(wave, GCHandleType.Pinned);
            try
            {
                var source = OpenMemory(input.AddrOfPinnedObject(), (nuint)wave.Length);
                if (source == 0 || !LoadWave(source, true, out var spec, out var samples, out var length))
                {
                    return null;
                }

                var clip = new Clip(wave, samples, checked((int)length), spec);
                var ready = false;
                try
                {
                    ready = clip.Open(cue == FullscreenAudioCue.Ambient, gain);
                    return ready ? clip : null;
                }
                finally
                {
                    if (!ready)
                    {
                        clip.Dispose();
                    }
                }
            }
            finally
            {
                input.Free();
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            initialized ??= false;
            return null;
        }
    }

    // SDL also decodes compressed WAVE. Check the encoding and every declared chunk size
    // before letting SDL allocate a buffer from those sizes.
    public static bool IsUncompressedWave(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 12 || !wave[..4].SequenceEqual("RIFF"u8) || !wave[8..12].SequenceEqual("WAVE"u8))
        {
            return false;
        }

        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(wave[4..]);
        if (riffSize < 4 || riffSize != wave.Length - 8)
        {
            return false;
        }

        var chunks = wave[12..];
        var formatSeen = false;
        var dataSeen = false;
        while (chunks.Length >= 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunks[4..]);
            var paddedSize = (long)size + (size & 1);
            if (paddedSize > chunks.Length - 8)
            {
                return false;
            }

            if (chunks[..4].SequenceEqual("fmt "u8))
            {
                if (formatSeen || !IsUncompressedFormat(chunks.Slice(8, (int)size)))
                {
                    return false;
                }
                formatSeen = true;
            }
            else if (chunks[..4].SequenceEqual("data"u8))
            {
                if (dataSeen || !formatSeen || size == 0)
                {
                    return false;
                }
                dataSeen = true;
            }

            chunks = chunks[(8 + (int)paddedSize)..];
        }

        return chunks.IsEmpty && dataSeen;
    }

    private static bool IsUncompressedFormat(ReadOnlySpan<byte> format)
    {
        if (format.Length < 16)
        {
            return false;
        }

        var tag = BinaryPrimitives.ReadUInt16LittleEndian(format);
        if (tag == 0xfffe && format.Length >= 40 && BinaryPrimitives.ReadUInt16LittleEndian(format[16..]) >= 22)
        {
            // WAVE_FORMAT_EXTENSIBLE PCM and IEEE float subtypes.
            var subtype = new Guid(format[24..40]);
            tag = subtype == new Guid("00000001-0000-0010-8000-00aa00389b71") ? (ushort)1
                : subtype == new Guid("00000003-0000-0010-8000-00aa00389b71") ? (ushort)3 : (ushort)0;
        }

        return tag is 1 or 3;
    }

    private sealed class Clip(byte[] wave, nint samples, int length, AudioSpec spec) : IDisposable
    {
        private const int MinimumLoopBytes = 4096;
        private readonly int frameSize = (spec.Format & 0xff) / 8 * spec.Channels;
        private AudioCallback? refill;
        private GCHandle shortLoop;
        private nint loopSamples = samples;
        private int loopLength = length;
        private int position;

        public byte[] Wave { get; } = wave;
        public nint Samples { get; } = samples;
        public int Length { get; } = length;
        public nint Stream { get; private set; }

        public bool Open(bool loop, float gain)
        {
            if (frameSize <= 0 || Length == 0 || Length % frameSize != 0)
            {
                return false;
            }

            if (loop)
            {
                if (Length < MinimumLoopBytes)
                {
                    // Batch short loops so a one-frame clip does not allocate once per frame in SDL.
                    var repeated = new byte[MinimumLoopBytes / Length * Length];
                    Marshal.Copy(Samples, repeated, 0, Length);
                    for (var offset = Length; offset < repeated.Length; offset += Length)
                    {
                        repeated.AsSpan(0, Length).CopyTo(repeated.AsSpan(offset));
                    }
                    shortLoop = GCHandle.Alloc(repeated, GCHandleType.Pinned);
                    loopSamples = shortLoop.AddrOfPinnedObject();
                    loopLength = repeated.Length;
                }
                refill = Refill;
            }
            Stream = OpenStream(DefaultPlaybackDevice, in spec, refill, 0);
            return Stream != 0 && SetGain(Stream, gain);
        }

        private void Refill(nint _, nint stream, int additional, int _total)
        {
            var needed = Math.Min(additional, 64 * 1024);
            while (needed > 0)
            {
                var frames = (needed + frameSize - 1) / frameSize;
                var count = Math.Min(loopLength - position, frames * frameSize);
                if (!Put(stream, loopSamples + position, count))
                {
                    return;
                }

                needed -= count;
                position = (position + count) % loopLength;
            }
        }

        public void Dispose()
        {
            if (Stream != 0)
            {
                Destroy(Stream);
                Stream = 0;
            }
            GC.KeepAlive(refill);
            if (shortLoop.IsAllocated)
            {
                shortLoop.Free();
            }
            Free(Samples);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AudioSpec(int Format, int Channels, int Frequency);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AudioCallback(nint userdata, nint stream, int additionalAmount, int totalAmount);

    [DllImport(Library, EntryPoint = "SDL_InitSubSystem")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Init(uint flags);

    [DllImport(Library, EntryPoint = "SDL_QuitSubSystem")]
    private static extern void Quit(uint flags);

    [DllImport(Library, EntryPoint = "SDL_IOFromConstMem")]
    private static extern nint OpenMemory(nint buffer, nuint length);

    [DllImport(Library, EntryPoint = "SDL_LoadWAV_IO")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool LoadWave(nint source, [MarshalAs(UnmanagedType.I1)] bool close, out AudioSpec spec,
        out nint buffer, out uint length);

    [DllImport(Library, EntryPoint = "SDL_free")]
    private static extern void Free(nint buffer);

    [DllImport(Library, EntryPoint = "SDL_OpenAudioDeviceStream")]
    private static extern nint OpenStream(uint device, in AudioSpec spec, AudioCallback? callback, nint userdata);

    [DllImport(Library, EntryPoint = "SDL_PutAudioStreamData")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Put(nint stream, nint buffer, int length);

    [DllImport(Library, EntryPoint = "SDL_ClearAudioStream")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Clear(nint stream);

    [DllImport(Library, EntryPoint = "SDL_FlushAudioStream")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Flush(nint stream);

    [DllImport(Library, EntryPoint = "SDL_SetAudioStreamGain")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetGain(nint stream, float gain);

    [DllImport(Library, EntryPoint = "SDL_PauseAudioStreamDevice")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Pause(nint stream);

    [DllImport(Library, EntryPoint = "SDL_ResumeAudioStreamDevice")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Resume(nint stream);

    [DllImport(Library, EntryPoint = "SDL_DestroyAudioStream")]
    private static extern void Destroy(nint stream);
}
