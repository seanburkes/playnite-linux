using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;
using Playnite.Platform.Sessions;
using Playnite.Steam;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private readonly FullscreenMediaLocator media;
    private readonly IFullscreenAudioPlayer audio;
    private readonly ISteamUriOpener trailerOpener;
    private readonly Dictionary<FullscreenAudioCue, Task<byte[]?>> mediaWaves = [];
    private bool ambientStarted;
    private bool ambientPlaying;
    private bool trailerOpening;

    private Slider VolumeSlider => Control<Slider>("FullscreenVolumeSlider");

    private void OnMediaFocus(object? sender, FocusChangedEventArgs args)
    {
        var navigated = args.NavigationMethod switch
        {
            NavigationMethod.Directional or NavigationMethod.Tab => args.Source is Button or Slider or TextBox or ListBoxItem,
            NavigationMethod.Pointer => args.Source is ListBoxItem,
            _ => false,
        };
        if (navigated)
        {
            _ = PlayUiCueAsync(FullscreenAudioCue.Navigation);
        }
    }

    private void OnMediaButtonClick(object? sender, RoutedEventArgs args) =>
        _ = PlayUiCueAsync(FullscreenAudioCue.Activation);

    private async Task PlayUiCueAsync(FullscreenAudioCue cue)
    {
        if (fullscreenClosed || !preferences.UiSoundsEnabled || preferences.Volume == 0)
        {
            return;
        }

        var pending = GetWave(cue);
        var wave = await pending;
        if (wave is not null && !fullscreenClosed && preferences.UiSoundsEnabled && preferences.Volume > 0
            && mediaWaves.GetValueOrDefault(cue) == pending)
        {
            audio.Play(cue, wave);
        }
    }

    private Task<byte[]?> GetWave(FullscreenAudioCue cue)
    {
        if (!mediaWaves.TryGetValue(cue, out var wave))
        {
            mediaWaves.Add(cue, wave = ReadWaveAsync(cue));
        }
        return wave;
    }

    private async Task<byte[]?> ReadWaveAsync(FullscreenAudioCue cue)
    {
        try
        {
            return await media.ReadAudioAsync(cue, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return null;
        }
    }

    private bool CanPlayAmbient => !fullscreenClosed && preferences.AmbientAudioEnabled && preferences.Volume > 0
        && IsActive && !trackedLaunch && sessions?.HasActiveSession != true;

    private void OnMediaSessionCompleted(GameSessionCompleted _session) => Dispatcher.Post(() => _ = UpdateAmbientAudioAsync());

    private async Task UpdateAmbientAudioAsync()
    {
        var shouldPlay = CanPlayAmbient;
        if (ambientStarted)
        {
            if (ambientPlaying != shouldPlay)
            {
                ambientPlaying = shouldPlay;
                audio.SetAmbientPaused(!shouldPlay);
            }
            return;
        }

        if (shouldPlay)
        {
            var pending = GetWave(FullscreenAudioCue.Ambient);
            var wave = await pending;
            if (wave is not null && CanPlayAmbient && !ambientStarted
                && mediaWaves.GetValueOrDefault(FullscreenAudioCue.Ambient) == pending)
            {
                ambientPlaying = ambientStarted = true;
                audio.Play(FullscreenAudioCue.Ambient, wave);
            }
        }
    }

    private void ApplyAudioPreferences(FullscreenPreferences previous)
    {
        if (previous.Volume != preferences.Volume)
        {
            audio.SetVolume(preferences.Volume);
        }

        if (previous.UiSoundsEnabled && !preferences.UiSoundsEnabled)
        {
            StopCue(FullscreenAudioCue.Navigation);
            StopCue(FullscreenAudioCue.Activation);
        }

        if (previous.AmbientAudioEnabled && !preferences.AmbientAudioEnabled)
        {
            ambientPlaying = ambientStarted = false;
            StopCue(FullscreenAudioCue.Ambient);
        }

        _ = UpdateAmbientAudioAsync();
    }

    private void StopCue(FullscreenAudioCue cue)
    {
        mediaWaves.Remove(cue);
        audio.Stop(cue);
    }

    private void OnToggleUiSounds(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { UiSoundsEnabled = !preferences.UiSoundsEnabled });

    private void OnToggleAmbientAudio(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { AmbientAudioEnabled = !preferences.AmbientAudioEnabled });

    private void OnVolumeChanged(object? sender, RangeBaseValueChangedEventArgs args)
    {
        if (SettingsPanel.IsVisible && args.NewValue != preferences.Volume)
        {
            ApplyPreferences(preferences with { Volume = args.NewValue });
        }
    }

    private void UpdateAudioSettingsUi()
    {
        SetToggleState("UiSoundsToggle", "UI sounds", preferences.UiSoundsEnabled);
        SetToggleState("AmbientAudioToggle", "Ambient audio", preferences.AmbientAudioEnabled);
        VolumeSlider.Value = preferences.Volume;
        Control<TextBlock>("FullscreenVolumeValue").Text = preferences.Volume.ToString("P0", CultureInfo.CurrentCulture);
    }

    private void NavigateSettings(GamepadButton button, IInputElement? focused)
    {
        if (ReferenceEquals(focused, VolumeSlider) && button is GamepadButton.Left or GamepadButton.Right)
        {
            var change = button == GamepadButton.Left ? -VolumeSlider.SmallChange : VolumeSlider.SmallChange;
            VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + change, VolumeSlider.Minimum, VolumeSlider.Maximum);
            return;
        }

        NavigateOverlayMenu(button, focused, SettingsPanel.GetLogicalDescendants().OfType<Control>()
            .Where(item => (item is Button or Slider) && item.IsEffectivelyVisible).ToArray());
    }

    private void UpdateTrailerAction(bool immersive, LibraryRow? row)
    {
        Control<Button>("PlayTrailerButton").IsVisible = immersive && row is not null && media.FindTrailer(row.Id) is not null;
    }

    private async void OnPlayTrailer(object? sender, RoutedEventArgs args)
    {
        if (trailerOpening || !IsImmersiveDetailsOpen || games.SelectedItem is not LibraryRow row
            || !Control<Button>("PlayTrailerButton").IsVisible)
        {
            return;
        }

        var path = media.FindTrailer(row.Id);
        if (path is null)
        {
            Control<Button>("PlayTrailerButton").IsVisible = false;
            FocusDetailsEntry();
            return;
        }

        trailerOpening = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var code = await trailerOpener.OpenAsync(new LaunchRequest(FlatpakSteamLauncher.DefaultOpenerPath, [path]), deadline.Token);
            if (code != 0)
            {
                ReportTrailerFailure(row.Id);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!fullscreenClosed)
            {
                ReportTrailerFailure(row.Id);
            }
        }
        catch (IOException)
        {
            ReportTrailerFailure(row.Id);
        }
        finally
        {
            trailerOpening = false;
        }
    }

    private void ReportTrailerFailure(Guid gameId)
    {
        if (!fullscreenClosed && IsShowingDetails(gameId))
        {
            SetStatus("Could not open the trailer in the desktop video player.");
        }
    }
}
