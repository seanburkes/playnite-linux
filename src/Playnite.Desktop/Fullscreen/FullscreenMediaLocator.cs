using System.Buffers.Binary;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

internal sealed class FullscreenMediaLocator(string libraryDirectory)
{
    private const int MaxUiBytes = 2 * 1024 * 1024;
    private const int MaxAmbientBytes = 32 * 1024 * 1024;
    private const long MaxTrailerBytes = 2L * 1024 * 1024 * 1024;
    private static readonly string[] TrailerExtensions = [".mp4", ".webm", ".mkv"];
    private readonly string mediaRoot = Path.Combine(Path.GetFullPath(libraryDirectory), "fullscreen-media");
    private readonly LinuxRegularFileProbe files = new();

    internal async Task<byte[]?> ReadAudioAsync(FullscreenAudioCue cue, CancellationToken cancellationToken)
    {
        var (name, limit) = cue switch
        {
            FullscreenAudioCue.Navigation => ("navigation.wav", MaxUiBytes),
            FullscreenAudioCue.Activation => ("activation.wav", MaxUiBytes),
            FullscreenAudioCue.Ambient => ("background.wav", MaxAmbientBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(cue)),
        };
        try
        {
            using var stream = files.OpenPackageFile(Path.Combine(mediaRoot, "audio", name));
            var length = stream.Length;
            if (length is <= 0 || length > limit)
            {
                return null;
            }

            var wave = new byte[(int)length];
            await stream.ReadExactlyAsync(wave, cancellationToken).ConfigureAwait(false);
            return SdlAudioPlayer.IsUncompressedWave(wave) ? wave : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    internal string? FindTrailer(Guid gameId)
    {
        if (mediaRoot.Any(char.IsControl))
        {
            return null;
        }

        var directory = Path.Combine(mediaRoot, "games", gameId.ToString("D"));
        Span<byte> header = stackalloc byte[16];
        foreach (var extension in TrailerExtensions)
        {
            var path = Path.Combine(directory, "trailer" + extension);
            try
            {
                // OpenPackageFile walks the absolute path without following links and pins
                // the regular inode before opening it for reads.
                using var stream = files.OpenPackageFile(path);
                var length = stream.Length;
                if (length < header.Length || length > MaxTrailerBytes)
                {
                    continue;
                }

                stream.ReadExactly(header);
                var leadingWord = BinaryPrimitives.ReadUInt32BigEndian(header);
                var matchesContainer = extension == ".mp4"
                    ? header[4..8].SequenceEqual("ftyp"u8) && leadingWord >= 16 && leadingWord <= length
                    : leadingWord == 0x1a45dfa3; // EBML header used by WebM and Matroska.
                if (matchesContainer)
                {
                    return path;
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Missing or unreadable candidates leave the next supported extension eligible.
                continue;
            }
        }

        return null;
    }
}
