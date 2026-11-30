using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using Playnite.Desktop.Fullscreen;
using Playnite.Platform.Linux;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class FullscreenMediaLocatorTests : IDisposable
{
    private readonly DirectoryInfo library = Directory.CreateTempSubdirectory("playnite-media-");
    private readonly Guid gameId = Guid.Parse("12aba320-ef84-4032-9919-4edf52112bee");
    private FullscreenMediaLocator Locator => new(library.FullName);

    [Theory]
    [InlineData(FullscreenAudioCue.Navigation, "navigation.wav")]
    [InlineData(FullscreenAudioCue.Activation, "activation.wav")]
    [InlineData(FullscreenAudioCue.Ambient, "background.wav")]
    public async Task Reads_pcm_wave_from_the_audio_directory(FullscreenAudioCue cue, string fileName)
    {
        var wave = MakeWave();
        File.WriteAllBytes(AudioPath(fileName), wave);

        Assert.Equal(wave, await Locator.ReadAudioAsync(cue, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("webm")]
    [InlineData("mkv")]
    public void Finds_trailer_in_the_canonical_game_id_directory(string extension)
    {
        var path = TrailerPath(gameId.ToString("D"), extension);
        File.WriteAllBytes(path, TrailerHeader(extension));

        Assert.Equal(path, Locator.FindTrailer(gameId));
        Assert.Null(Locator.FindTrailer(Guid.NewGuid()));
    }

    [Fact]
    public void Ignores_misnamed_ids_traversal_targets_unsupported_extensions_and_disguised_files()
    {
        File.WriteAllBytes(TrailerPath(gameId.ToString("N"), "mp4"), TrailerHeader("mp4"));
        File.WriteAllBytes(TrailerPath(gameId.ToString("D").ToUpperInvariant(), "mp4"), TrailerHeader("mp4"));
        File.WriteAllBytes(TrailerPath("..", "mp4"), TrailerHeader("mp4"));
        File.WriteAllBytes(TrailerPath(gameId.ToString("D"), "avi"), TrailerHeader("mp4"));
        File.WriteAllText(TrailerPath(gameId.ToString("D"), "mp4"), "#!/bin/sh\necho not a video\n");

        Assert.Null(Locator.FindTrailer(gameId));
    }

    [Fact]
    public async Task Rejects_symlink_files_and_directory_components()
    {
        var token = TestContext.Current.CancellationToken;
        var realAudio = AudioPath("actual.wav");
        File.WriteAllBytes(realAudio, MakeWave());
        var audioLink = AudioPath("navigation.wav");
        File.CreateSymbolicLink(audioLink, realAudio);
        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Navigation, token));

        var outside = library.CreateSubdirectory("outside");
        var trailer = TrailerPath(gameId.ToString("D"), "mp4");
        var realTrailer = Path.Combine(outside.FullName, "trailer.mp4");
        File.WriteAllBytes(realTrailer, TrailerHeader("mp4"));
        File.CreateSymbolicLink(trailer, realTrailer);
        Assert.Null(Locator.FindTrailer(gameId));

        File.Delete(trailer);
        var gameDirectory = Path.GetDirectoryName(trailer)!;
        Directory.Delete(gameDirectory);
        Directory.CreateSymbolicLink(gameDirectory, Path.GetRelativePath(Path.GetDirectoryName(gameDirectory)!, outside.FullName));
        Assert.Null(Locator.FindTrailer(gameId));

        var media = Path.Combine(library.FullName, "fullscreen-media");
        var movedMedia = Path.Combine(outside.FullName, "media");
        Directory.Move(media, movedMedia);
        File.WriteAllBytes(Path.Combine(movedMedia, "audio", "activation.wav"), MakeWave());
        Directory.CreateSymbolicLink(media, movedMedia);
        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Activation, token));
    }

    [Fact]
    public async Task Rejects_fifo_socket_and_directory_entries_without_reading_them()
    {
        var token = TestContext.Current.CancellationToken;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(AudioPath("navigation.wav")));
        Directory.CreateDirectory(AudioPath("activation.wav"));
        var fifo = TrailerPath(gameId.ToString("D"), "mp4");
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo")
        {
            UseShellExecute = false,
            ArgumentList = { fifo },
        })!;
        await process.WaitForExitAsync(token);
        Assert.Equal(0, process.ExitCode);

        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Navigation, token));
        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Activation, token));
        Assert.Null(Locator.FindTrailer(gameId));
    }

    [Fact]
    public async Task Enforces_each_limit_before_reading_the_file()
    {
        var token = TestContext.Current.CancellationToken;
        MakeSparseWave(AudioPath("navigation.wav"), 2 * 1024 * 1024 + 2);
        MakeSparseWave(AudioPath("background.wav"), 32 * 1024 * 1024 + 2);
        var trailer = TrailerPath(gameId.ToString("D"), "mp4");
        MakeSparseFile(trailer, TrailerHeader("mp4"), 2L * 1024 * 1024 * 1024);
        Assert.Equal(trailer, Locator.FindTrailer(gameId));
        MakeSparseFile(trailer, TrailerHeader("mp4"), 2L * 1024 * 1024 * 1024 + 1);

        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Navigation, token));
        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Ambient, token));
        Assert.Null(Locator.FindTrailer(gameId));
    }

    [Theory]
    [InlineData(4, uint.MaxValue)] // RIFF declares bytes past EOF.
    [InlineData(16, uint.MaxValue)] // fmt chunk declares bytes past EOF.
    [InlineData(20, 0x00010011u)] // IMA ADPCM in a WAV container.
    [InlineData(40, uint.MaxValue)] // data chunk declares bytes past EOF.
    public async Task Rejects_compressed_or_malformed_wave_headers(int offset, uint damagedValue)
    {
        var wave = MakeWave();
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(offset), damagedValue);
        File.WriteAllBytes(AudioPath("activation.wav"), wave);

        Assert.Null(await Locator.ReadAudioAsync(FullscreenAudioCue.Activation, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Every_truncated_prefix_of_a_valid_wave_is_rejected()
    {
        var wave = MakeWave();
        for (var length = 0; length < wave.Length; length++)
        {
            Assert.False(SdlAudioPlayer.IsUncompressedWave(wave.AsSpan(0, length)));
        }
    }

    internal static byte[] MakeWave() =>
    [
        0x52, 0x49, 0x46, 0x46, 40, 0, 0, 0, 0x57, 0x41, 0x56, 0x45, // RIFF WAVE
        0x66, 0x6d, 0x74, 0x20, 16, 0, 0, 0, 1, 0, 1, 0, // PCM, mono
        0x80, 0x3e, 0, 0, 0x00, 0x7d, 0, 0, 2, 0, 16, 0, // 16 kHz, 16 bit
        0x64, 0x61, 0x74, 0x61, 4, 0, 0, 0, 0, 0, 0, 0, // Two silent sample frames
    ];

    internal static byte[] TrailerHeader(string extension) => extension == "mp4"
        ? [0, 0, 0, 16, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6f, 0x6d, 0, 0, 0, 0] // ftyp isom
        : [0x1a, 0x45, 0xdf, 0xa3, 0x8b, 0x42, 0x82, 0x88, 0x6d, 0x61, 0x74, 0x72, 0x6f, 0x73, 0x6b, 0x61];

    private string AudioPath(string fileName) => Path.Combine(
        library.CreateSubdirectory(Path.Combine("fullscreen-media", "audio")).FullName, fileName);

    private string TrailerPath(string id, string extension)
    {
        var directory = Directory.CreateDirectory(Path.Combine(library.FullName, "fullscreen-media", "games", id));
        return Path.Combine(directory.FullName, "trailer." + extension);
    }

    private static void MakeSparseFile(string path, byte[] header, long size)
    {
        using var stream = File.Create(path);
        stream.Write(header);
        stream.SetLength(size);
    }

    private static void MakeSparseWave(string path, int size)
    {
        var header = MakeWave();
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), size - 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), size - 44);
        MakeSparseFile(path, header, size);
    }

    public void Dispose() => library.Delete(recursive: true);
}
