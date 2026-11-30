using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Headless;
using Avalonia.Media;
using Playnite.Core;
using Playnite.Desktop.Fullscreen;
using Playnite.Desktop.Shell;
using Xunit;

namespace Playnite.Smoke.Tests;

[Collection("HeadlessScreens")]
public sealed class FullscreenPaletteServiceTests
{
    private static readonly Color Backdrop = Color.FromRgb(0x10, 0x18, 0x2C);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public void Extracts_a_deterministic_accent_from_synthetic_colours()
    {
        var red = SolidThumbnail(64, 64, 220, 40, 40, 255);
        var first = FullscreenPaletteService.ComputePalette(red, Backdrop);
        var second = FullscreenPaletteService.ComputePalette(red, Backdrop);

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.True(first!.Accent.R > first.Accent.G * 2);
        Assert.True(first.Accent.R > first.Accent.B);
        Assert.True(FullscreenPaletteService.ContrastRatio(first.OnAccent, first.Accent)
            >= FullscreenPaletteService.MinimumContrastOnAccent);
        Assert.True(FullscreenPaletteService.ContrastRatio(first.Accent, Backdrop)
            >= FullscreenPaletteService.MinimumContrastOnBackdrop);
        Assert.True(first.Scrim.A <= FullscreenPaletteService.MaxScrimAlpha);
        Assert.Equal(first.Accent.R, first.Scrim.R);
        Assert.Equal(first.Accent.G, first.Scrim.G);
        Assert.Equal(first.Accent.B, first.Scrim.B);
    }

    [Fact]
    public void Dominant_hue_wins_and_untinted_or_transparent_artwork_has_no_palette()
    {
        var blue = FullscreenPaletteService.ComputePalette(SolidThumbnail(48, 48, 30, 60, 210, 255), Backdrop);
        Assert.NotNull(blue);
        Assert.True(blue!.Accent.B > blue.Accent.R);
        Assert.True(blue.Accent.B > blue.Accent.G);

        Assert.Null(FullscreenPaletteService.ComputePalette(SolidThumbnail(32, 32, 120, 120, 120, 255), Backdrop));
        Assert.Null(FullscreenPaletteService.ComputePalette(SolidThumbnail(32, 32, 255, 0, 0, 0), Backdrop));
        Assert.Null(FullscreenPaletteService.ComputePalette(SolidThumbnail(32, 32, 4, 4, 4, 255), Backdrop));
    }

    [Fact]
    public void Dominant_hue_is_chosen_from_weighted_regions_not_the_first_pixel()
    {
        var green = Color.FromRgb(40, 220, 80);
        var blue = Color.FromRgb(40, 60, 220);
        var palette = FullscreenPaletteService.ComputePalette(
            TwoToneThumbnail(80, 80, green, 75, blue), Backdrop);

        Assert.NotNull(palette);
        Assert.True(palette!.Accent.G > palette.Accent.B);
        Assert.True(palette.Accent.G > palette.Accent.R);
        Assert.Equal(FullscreenPaletteService.ComputePalette(
            TwoToneThumbnail(80, 80, green, 75, blue), Backdrop), palette);
    }

    [Fact]
    public void Clamps_low_contrast_accents_and_keeps_the_foreground_accessible()
    {
        var nearBackdrop = Color.FromRgb(40, 40, 44);
        var clamped = FullscreenPaletteService.EnsureContrastOnBackdrop(nearBackdrop, Backdrop);
        Assert.NotEqual(nearBackdrop, clamped);
        Assert.True(FullscreenPaletteService.ContrastRatio(clamped, Backdrop)
            >= FullscreenPaletteService.MinimumContrastOnBackdrop);

        foreach (var color in new[]
                 {
                     Colors.White, Colors.Black, Colors.Red, Colors.Lime,
                     Color.FromRgb(120, 120, 120), Color.FromRgb(90, 60, 30), Color.FromRgb(8, 8, 12),
                 })
        {
            var (accent, foreground) = FullscreenPaletteService.EnsureAccessibleAccent(color);
            Assert.True(FullscreenPaletteService.ContrastRatio(foreground, accent)
                >= FullscreenPaletteService.MinimumContrastOnAccent);
            Assert.True(foreground == Colors.White || foreground == Colors.Black);
        }
    }

    [Fact]
    public async Task Artwork_revision_key_changes_when_the_file_is_replaced_and_stale_bytes_are_dropped()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-palette-revision-");
        try
        {
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            var path = Path.Combine(files.FullName, "hero.png");
            var red = CreateSolidPng(8, 8, 240, 20, 20);
            var blue = CreateSolidPng(8, 8, 20, 20, 240);
            Assert.Equal(red.Length, blue.Length);
            await File.WriteAllBytesAsync(path, red, token);

            using var loader = new LibraryArtworkLoader(Path.Combine(directory.FullName, "library.sqlite"));
            var row = new LibraryRow(Guid.NewGuid(), "Revision", "1") { CoverImage = "hero.png" };
            var first = loader.ResolveArtworkAsset(row, ArtworkSlot.Cover);
            Assert.NotNull(first);
            Assert.Equal(red, await loader.GetOrReadBytesAsync(first.Path, token));
            var firstWriteTime = File.GetLastWriteTimeUtc(path);

            // Same length and preserved mtime: the content fingerprint must still change the key.
            await File.WriteAllBytesAsync(path, blue, token);
            File.SetLastWriteTimeUtc(path, firstWriteTime);

            var second = loader.ResolveArtworkAsset(row, ArtworkSlot.Cover);
            Assert.NotNull(second);
            Assert.NotEqual(first.Key, second.Key);
            Assert.Equal(blue, await loader.GetOrReadBytesAsync(second.Path, token));
            Assert.Equal(blue, await loader.GetOrReadBytesAsync(first.Path, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Palette_cache_reuses_exact_assets_and_stays_within_its_entry_bound()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-palette-cache-");
        try
        {
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            for (var index = 0; index < 3; index++)
            {
                await File.WriteAllBytesAsync(
                    Path.Combine(files.FullName, $"art{index}.png"),
                    CreateSolidPng(8, 8, (byte)(40 + (index * 60)), 40, 200), token);
            }

            using var loader = new LibraryArtworkLoader(Path.Combine(directory.FullName, "library.sqlite"));
            var calls = 0;
            using var service = new FullscreenPaletteService(
                loader,
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<PaletteThumbnail?>(
                        SolidThumbnail(32, 32, 220, 40, 40, 255));
                },
                maxCacheEntries: 2,
                maxCacheBytes: 1024 * 1024);
            var rows = Enumerable.Range(0, 3)
                .Select(index => new LibraryRow(Guid.NewGuid(), $"Game {index}", $"{index}")
                {
                    CoverImage = $"art{index}.png",
                })
                .ToArray();

            Assert.NotNull(await service.GetAsync(rows[0], token));
            Assert.NotNull(await service.GetAsync(rows[0], token));
            Assert.Equal(1, calls);
            Assert.NotNull(await service.GetAsync(rows[1], token));
            Assert.NotNull(await service.GetAsync(rows[2], token));
            Assert.Equal(3, calls);
            Assert.Equal(2, service.CachedEntryCount);
            Assert.True(service.CachedBytes <= FullscreenPaletteService.MaxCacheBytes);

            // art0 was evicted, so a revisit computes again while the count stays bounded.
            Assert.NotNull(await service.GetAsync(rows[0], token));
            Assert.Equal(4, calls);
            Assert.Equal(2, service.CachedEntryCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Missing_malformed_and_transparent_artwork_yield_no_palette()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-palette-fallbacks-");
        try
        {
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await File.WriteAllTextAsync(Path.Combine(files.FullName, "malformed.png"), "not an image", token);
            await File.WriteAllBytesAsync(Path.Combine(files.FullName, "clear.png"),
                CreateSolidPng(16, 16, 255, 0, 0, 0), token);
            await File.WriteAllBytesAsync(Path.Combine(files.FullName, "valid.png"),
                CreateSolidPng(16, 16, 220, 40, 40), token);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await session.Dispatch(async () =>
            {
                using var loader = new LibraryArtworkLoader(Path.Combine(directory.FullName, "library.sqlite"));
                using var service = new FullscreenPaletteService(loader);
                Assert.Null(await service.GetAsync(
                    new LibraryRow(Guid.NewGuid(), "Missing", "1"), token));
                Assert.Null(await service.GetAsync(
                    new LibraryRow(Guid.NewGuid(), "Malformed", "2") { CoverImage = "malformed.png" }, token));
                Assert.Null(await service.GetAsync(
                    new LibraryRow(Guid.NewGuid(), "Transparent", "3") { CoverImage = "clear.png" }, token));
                Assert.NotNull(await service.GetAsync(
                    new LibraryRow(Guid.NewGuid(), "Valid", "4") { CoverImage = "valid.png" }, token));
                Assert.Equal(1, service.ComputationCount);
                // The transparent file decodes but yields no tint; only the valid file publishes.
                Assert.Equal(2, loader.PaletteDecodeCount);
                return true;
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Replaced_artwork_recomputes_the_palette_instead_of_reusing_the_cached_one()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-palette-replace-");
        try
        {
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            var path = Path.Combine(files.FullName, "hero.png");
            var red = CreateSolidPng(16, 16, 240, 20, 20);
            var blue = CreateSolidPng(16, 16, 20, 20, 240);
            Assert.Equal(red.Length, blue.Length);
            await File.WriteAllBytesAsync(path, red, token);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await session.Dispatch(async () =>
            {
                using var loader = new LibraryArtworkLoader(Path.Combine(directory.FullName, "library.sqlite"));
                using var service = new FullscreenPaletteService(loader);
                var row = new LibraryRow(Guid.NewGuid(), "Replace", "1") { CoverImage = "hero.png" };
                var first = await service.GetAsync(row, token);
                Assert.NotNull(first);
                Assert.True(first.Accent.R > first.Accent.G * 2);

                var writeTime = File.GetLastWriteTimeUtc(path);
                await File.WriteAllBytesAsync(path, blue, token);
                File.SetLastWriteTimeUtc(path, writeTime);

                var second = await service.GetAsync(row, token);
                Assert.NotNull(second);
                Assert.True(second.Accent.B > second.Accent.R * 2);
                Assert.NotEqual(first.Accent, second.Accent);
                Assert.Equal(2, service.ComputationCount);
                Assert.Equal(2, service.CachedEntryCount);
                return true;
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Cancelled_request_does_not_cache_or_publish_a_late_result()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-palette-cancel-");
        try
        {
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await File.WriteAllBytesAsync(Path.Combine(files.FullName, "hero.png"),
                CreateSolidPng(8, 8, 220, 40, 40), token);
            using var loader = new LibraryArtworkLoader(Path.Combine(directory.FullName, "library.sqlite"));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<PaletteThumbnail?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new FullscreenPaletteService(loader, async (_, _) =>
            {
                started.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            });
            using var cancellation = new CancellationTokenSource();
            var row = new LibraryRow(Guid.NewGuid(), "Cancel", "1") { CoverImage = "hero.png" };
            var request = service.GetAsync(row, cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            cancellation.Cancel();
            release.TrySetResult(SolidThumbnail(32, 32, 220, 40, 40, 255));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(0, service.CachedEntryCount);
            Assert.Equal(0, service.ComputationCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static PaletteThumbnail SolidThumbnail(
        int width, int height, byte r, byte g, byte b, byte a)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var index = 0; index < width * height; index++)
        {
            var pixel = index * 4;
            pixels[pixel] = b;
            pixels[pixel + 1] = g;
            pixels[pixel + 2] = r;
            pixels[pixel + 3] = a;
        }

        return new PaletteThumbnail(pixels, width, height, stride);
    }

    private static PaletteThumbnail TwoToneThumbnail(
        int width, int height, Color dominant, int dominantPercent, Color minority)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var dominantRows = height * dominantPercent / 100;
        for (var y = 0; y < height; y++)
        {
            var color = y < dominantRows ? dominant : minority;
            for (var x = 0; x < width; x++)
            {
                var pixel = (y * stride) + (x * 4);
                pixels[pixel] = color.B;
                pixels[pixel + 1] = color.G;
                pixels[pixel + 2] = color.R;
                pixels[pixel + 3] = 255;
            }
        }

        return new PaletteThumbnail(pixels, width, height, stride);
    }

    private static byte[] CreateSolidPng(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var rowStride = 1 + (width * 4);
        var raw = new byte[rowStride * height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowStride;
            raw[rowStart] = 0;
            for (var x = 0; x < width; x++)
            {
                var pixel = rowStart + 1 + (x * 4);
                raw[pixel] = r;
                raw[pixel + 1] = g;
                raw[pixel + 2] = b;
                raw[pixel + 3] = a;
            }
        }

        byte[] compressed;
        using (var zlibBuffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibBuffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = zlibBuffer.ToArray();
        }

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;

        using var output = new MemoryStream();
        output.Write(PngSignature);
        WriteChunk(output, "IHDR", ihdr);
        WriteChunk(output, "IDAT", compressed);
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header[..4], payload.Length);
        Encoding.ASCII.GetBytes(type, header[4..8]);
        output.Write(header);
        output.Write(payload);

        var crc = Crc32.Append(0, header[4..8]);
        crc = Crc32.Append(crc, payload);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }
}
