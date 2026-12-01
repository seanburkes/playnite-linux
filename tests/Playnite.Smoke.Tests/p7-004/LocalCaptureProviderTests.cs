using System.Diagnostics;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class LocalCaptureProviderTests : IDisposable
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly byte[] MinimalJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==");

    private static readonly byte[] MinimalWebP =
    [
        0x52, 0x49, 0x46, 0x46, 0x1A, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50,
        0x56, 0x50, 0x38, 0x20, 0x0A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x9D, 0x01, 0x2A, 0x01, 0x00, 0x01, 0x00,
    ];

    private static readonly byte[] HugeWebP =
    [
        0x52, 0x49, 0x46, 0x46, 0x1A, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50,
        0x56, 0x50, 0x38, 0x58, 0x0A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x2F, 0x75, 0x00, 0x2F, 0x75, 0x00,
    ];

    private readonly DirectoryInfo library = Directory.CreateTempSubdirectory("playnite-captures-");
    private readonly Guid gameId = Guid.Parse("12aba320-ef84-4032-9919-4edf52112bee");

    private LocalCaptureProvider Provider => new(library.FullName);

    [Fact]
    public async Task Pages_newest_first_with_a_cursor_and_clamps_the_page_size()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = GameDirectory();
        for (var index = 0; index < 30; index++)
        {
            WriteCapture(directory, $"capture-{index:D2}.png", OnePixelPng, index);
        }

        var provider = Provider;
        Assert.True(await provider.HasCapturesAsync(gameId, token));
        var first = await provider.GetCapturesAsync(new CapturePageRequest(gameId, null, 24), token);
        Assert.True(first.Succeeded);
        Assert.Equal(30, first.TotalCount);
        Assert.Equal(24, first.Items.Count);
        Assert.Equal("capture-00.png", first.Items[0].CaptureId);
        Assert.Equal("capture-23.png", first.Items[^1].CaptureId);
        Assert.NotNull(first.NextCursor);
        Assert.StartsWith("v1:30:", first.Revision, StringComparison.Ordinal);

        var second = await provider.GetCapturesAsync(
            new CapturePageRequest(gameId, first.NextCursor, 24), token);
        Assert.Equal(6, second.Items.Count);
        Assert.Equal("capture-24.png", second.Items[0].CaptureId);
        Assert.Equal("capture-29.png", second.Items[^1].CaptureId);
        Assert.Null(second.NextCursor);
        Assert.Equal(first.Revision, second.Revision);

        var clampedHigh = await provider.GetCapturesAsync(new CapturePageRequest(gameId, null, 100), token);
        Assert.Equal(CapturePageLimits.MaxPageSize, clampedHigh.Items.Count);
        var clampedLow = await provider.GetCapturesAsync(new CapturePageRequest(gameId, null, 0), token);
        Assert.Single(clampedLow.Items);
    }

    [Fact]
    public async Task Accepts_only_regular_bounded_supported_images()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = GameDirectory();
        WriteCapture(directory, "valid.png", OnePixelPng, 1);
        WriteCapture(directory, "valid.jpg", MinimalJpeg, 2);
        WriteCapture(directory, "valid.jpeg", MinimalJpeg, 3);
        WriteCapture(directory, "valid.webp", MinimalWebP, 4);
        WriteCapture(directory, "huge.webp", HugeWebP, 9);
        WriteCapture(directory, "ignored.gif", OnePixelPng, 5);
        WriteCapture(directory, "disguised.png", "not an image"u8.ToArray(), 6);

        var oversized = Path.Combine(directory, "oversized.png");
        WriteFile(oversized, OnePixelPng, 7);
        using (var stream = File.OpenWrite(oversized))
        {
            stream.SetLength(LocalCaptureProvider.MaxCaptureFileBytes + 1);
        }

        var huge = (byte[])OnePixelPng.Clone();
        huge[16] = 0;
        huge[17] = 0;
        huge[18] = 0x4E;
        huge[19] = 0x20; // 20000 px
        huge[20] = 0;
        huge[21] = 0;
        huge[22] = 0x4E;
        huge[23] = 0x20;
        WriteCapture(directory, "huge.png", huge, 8);

        var outside = Path.Combine(library.FullName, "outside.png");
        File.WriteAllBytes(outside, OnePixelPng);
        File.CreateSymbolicLink(Path.Combine(directory, "linked.png"), outside);

        var fifo = Path.Combine(directory, "pipe.png");
        using (var process = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo")
        {
            UseShellExecute = false,
            ArgumentList = { fifo },
        })!)
        {
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
        }

        var page = await Provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.True(page.Succeeded);
        Assert.Equal(
            ["valid.png", "valid.jpg", "valid.jpeg", "valid.webp"],
            page.Items.Select(item => item.CaptureId).ToArray());
        Assert.Equal(1, Assert.Single(page.Items, item => item.CaptureId == "valid.png").Width);
        Assert.Equal(1, Assert.Single(page.Items, item => item.CaptureId == "valid.webp").Height);
    }

    [Fact]
    public async Task Rejects_symlinked_captures_and_game_directories()
    {
        var token = TestContext.Current.CancellationToken;
        var outside = Directory.CreateDirectory(Path.Combine(library.FullName, "outside"));
        File.WriteAllBytes(Path.Combine(outside.FullName, "capture.png"), OnePixelPng);
        var captures = Path.Combine(library.FullName, "captures");
        Directory.CreateDirectory(captures);
        Directory.CreateSymbolicLink(Path.Combine(captures, gameId.ToString("D")), outside.FullName);

        var provider = Provider;
        Assert.False(await provider.HasCapturesAsync(gameId, token));
        var linkedGame = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.Empty(linkedGame.Items);

        Directory.Delete(Path.Combine(captures, gameId.ToString("D")));
        Directory.Delete(captures);
        Directory.CreateSymbolicLink(captures, outside.FullName);
        Assert.False(await provider.HasCapturesAsync(gameId, token));
        Assert.Empty((await provider.GetCapturesAsync(new CapturePageRequest(gameId), token)).Items);
    }

    [Fact]
    public async Task Resolves_a_symlinked_library_root_but_still_rejects_captures_links()
    {
        var token = TestContext.Current.CancellationToken;
        var target = Directory.CreateDirectory(Path.Combine(library.FullName, "real-library"));
        var link = Path.Combine(library.FullName, "linked-library");
        Directory.CreateSymbolicLink(link, target.FullName);
        var provider = new LocalCaptureProvider(link);
        var captures = Directory.CreateDirectory(Path.Combine(
            target.FullName, "captures", gameId.ToString("D")));
        File.WriteAllBytes(Path.Combine(captures.FullName, "one.png"), OnePixelPng);

        Assert.True(await provider.HasCapturesAsync(gameId, token));
        Assert.Single((await provider.GetCapturesAsync(new CapturePageRequest(gameId), token)).Items);
    }

    [Fact]
    public async Task Validates_a_missing_root_lazily_after_the_profile_is_created()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(library.FullName, "fresh-library");
        var provider = new LocalCaptureProvider(root);
        Assert.False(await provider.HasCapturesAsync(gameId, token));

        var captures = Directory.CreateDirectory(Path.Combine(root, "captures", gameId.ToString("D")));
        File.WriteAllBytes(Path.Combine(captures.FullName, "one.png"), OnePixelPng);
        Assert.True(await provider.HasCapturesAsync(gameId, token));
    }

    [Fact]
    public async Task Revision_changes_when_capture_files_change()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = GameDirectory();
        WriteCapture(directory, "one.png", OnePixelPng, 1);
        var provider = Provider;
        var first = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.Single(first.Items);

        WriteCapture(directory, "two.png", OnePixelPng, 0);
        var second = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.Equal(2, second.TotalCount);
        Assert.NotEqual(first.Revision, second.Revision);

        File.Delete(Path.Combine(directory, "one.png"));
        var third = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.Single(third.Items);
        Assert.NotEqual(second.Revision, third.Revision);
    }

    [Fact]
    public async Task Missing_empty_and_unconfigured_folders_are_empty_pages()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = Provider;
        var missing = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.True(missing.Succeeded);
        Assert.Empty(missing.Items);
        Assert.Equal(0, missing.TotalCount);

        Directory.CreateDirectory(GameDirectory());
        var empty = await provider.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.True(empty.Succeeded);
        Assert.Empty(empty.Items);

        var unconfigured = new LocalCaptureProvider();
        var none = await unconfigured.GetCapturesAsync(new CapturePageRequest(gameId), token);
        Assert.True(none.Succeeded);
        Assert.Empty(none.Items);
        Assert.False(await unconfigured.HasCapturesAsync(gameId, token));
    }

    [Fact]
    public async Task Cursor_that_no_longer_matches_starts_from_the_first_page()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = GameDirectory();
        for (var index = 0; index < 26; index++)
        {
            WriteCapture(directory, $"capture-{index:D2}.png", OnePixelPng, index);
        }

        var provider = Provider;
        var first = await provider.GetCapturesAsync(new CapturePageRequest(gameId, null, 24), token);
        Assert.NotNull(first.NextCursor);
        File.Delete(Path.Combine(directory, "capture-23.png"));

        var restarted = await provider.GetCapturesAsync(
            new CapturePageRequest(gameId, first.NextCursor, 24), token);
        Assert.Equal("capture-00.png", restarted.Items[0].CaptureId);
        Assert.Equal(24, restarted.Items.Count);
    }

    [Fact]
    public async Task Does_not_scan_before_a_request_and_reports_invalid_input_as_a_failure()
    {
        var token = TestContext.Current.CancellationToken;
        WriteCapture(GameDirectory(), "one.png", OnePixelPng, 0);
        var provider = Provider;
        Assert.Equal(0, provider.ScanCount);

        Assert.True(await provider.HasCapturesAsync(gameId, token));
        Assert.Equal(1, provider.ScanCount);

        var failed = await provider.GetCapturesAsync(new CapturePageRequest(Guid.Empty), token);
        Assert.False(failed.Succeeded);
        Assert.Empty(failed.Items);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));
    }

    private string GameDirectory() =>
        Directory.CreateDirectory(Path.Combine(library.FullName, "captures", gameId.ToString("D"))).FullName;

    private static void WriteCapture(string directory, string name, byte[] bytes, int minutesAgo)
    {
        var path = Path.Combine(directory, name);
        WriteFile(path, bytes, minutesAgo);
    }

    private static void WriteFile(string path, byte[] bytes, int minutesAgo)
    {
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    public void Dispose() => library.Delete(recursive: true);
}
