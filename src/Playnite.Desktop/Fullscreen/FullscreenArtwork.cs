using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

/// <summary>Owns the image and pending decode for one reusable fullscreen artwork slot.</summary>
internal sealed class FullscreenArtwork(
    Image image, LibraryArtworkLoader loader, ArtworkSlot slot, int decodeWidth) : IDisposable
{
    private CancellationTokenSource? pending;
    private Bitmap? bitmap;

    public Task ShowAsync(LibraryRow? row)
    {
        Clear();
        if (row is null)
        {
            return Task.CompletedTask;
        }

        var request = new CancellationTokenSource();
        pending = request;
        return LoadAsync(row, request);
    }

    public void Dispose() => Clear();

    private void Clear()
    {
        pending?.Cancel();
        pending = null;
        image.Source = null;
        bitmap?.Dispose();
        bitmap = null;
    }

    private async Task LoadAsync(LibraryRow row, CancellationTokenSource request)
    {
        Bitmap? decoded = null;
        try
        {
            decoded = await loader.LoadBitmapAsync(row, slot, decodeWidth, request.Token);
            request.Token.ThrowIfCancellationRequested();
            image.Source = bitmap = decoded;
            decoded = null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen artwork load failed ({exception.GetType().Name}).");
        }
        finally
        {
            decoded?.Dispose();
            if (ReferenceEquals(pending, request))
            {
                pending = null;
            }
            request.Dispose();
        }
    }
}
