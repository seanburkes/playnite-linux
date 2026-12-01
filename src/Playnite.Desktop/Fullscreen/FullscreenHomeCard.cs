using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

/// <summary>One rendered Home card: a stable game identity, a reason line, and artwork inputs.</summary>
public sealed record FullscreenHomeCard(Guid GameId, string Name, string Reason, LibraryRow Row);
