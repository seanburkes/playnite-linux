using Playnite.Core.Hosting;
using Playnite.Platform.DesktopIntegration;
using Playnite.Platform.Linux.DesktopIntegration;
using Playnite.SDK;

namespace Playnite.Desktop.Fullscreen;

/// <summary>Presents notifications in the fullscreen drawer and mirrors them to the desktop when available.</summary>
public sealed class FullscreenNotificationHost(INotificationHost? osHost) : INotificationHost
{
    private static readonly NotificationHostResult Presented = new(NotificationHostStatus.Presented);

    public FullscreenNotificationHost() : this(new NotificationServiceHost(LinuxNotificationService.CreateDefault()))
    {
    }

    public async Task<NotificationHostResult> PresentAsync(
        NotificationMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (osHost is not null)
            {
                await osHost.PresentAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Desktop notification presentation failed ({exception.GetType().Name}).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Presented;
    }

    public async Task<NotificationHostResult> DismissAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (osHost is not null)
            {
                await osHost.DismissAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Desktop notification dismissal failed ({exception.GetType().Name}).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Presented;
    }
}
