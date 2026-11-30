using Playnite.Core.Hosting;
using Playnite.Desktop.Fullscreen;
using Playnite.SDK;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class FullscreenNotificationHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drawer_keeps_notifications_when_the_os_host_is_unavailable_or_throws(bool throws)
    {
        var osHost = new UnavailableHost(throws);
        var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost));
        var message = new NotificationMessage("sync", "Sync failed.", NotificationType.Error);

        var published = await notifications.PublishAsync(message, TestContext.Current.CancellationToken);

        Assert.Equal(NotificationPublishStatus.Published, published.Status);
        Assert.Same(message, Assert.Single(notifications.Messages));
        Assert.Same(message, osHost.Presented);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drawer_dismissal_is_best_effort_when_the_os_host_is_unavailable_or_throws(bool throws)
    {
        var token = TestContext.Current.CancellationToken;
        var osHost = new UnavailableHost(throws);
        var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost));
        await notifications.PublishAsync(new NotificationMessage("one", "One"), token);
        await notifications.PublishAsync(new NotificationMessage("two", "Two"), token);

        var single = await notifications.DismissAsync("one", token);
        var rest = await notifications.DismissAllAsync(token);

        Assert.True(single.IsDismissed);
        Assert.Null(single.Diagnostic);
        Assert.Equal(1, rest.Dismissed);
        Assert.False(rest.HasFailures);
        Assert.Empty(notifications.Messages);
        Assert.Equal(["one", "two"], osHost.Dismissed);
    }

    [Fact]
    public async Task Drawer_can_present_without_an_os_host()
    {
        var host = new FullscreenNotificationHost(osHost: null);
        var result = await host.PresentAsync(new NotificationMessage("games", "Games synced."), TestContext.Current.CancellationToken);
        Assert.True(result.WasPresented);
    }

    private sealed class UnavailableHost(bool throws) : INotificationHost
    {
        public NotificationMessage? Presented { get; private set; }
        public List<string> Dismissed { get; } = [];

        public Task<NotificationHostResult> PresentAsync(NotificationMessage message, CancellationToken cancellationToken)
        {
            Presented = message;
            return Respond();
        }

        public Task<NotificationHostResult> DismissAsync(string id, CancellationToken cancellationToken)
        {
            Dismissed.Add(id);
            return Respond();
        }

        private Task<NotificationHostResult> Respond() => throws
            ? throw new InvalidOperationException("Simulated OS host failure.")
            : Task.FromResult(new NotificationHostResult(NotificationHostStatus.Unavailable));
    }
}
