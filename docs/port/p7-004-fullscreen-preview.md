# Fullscreen library preview

The desktop library exposes **Fullscreen** alongside its usual library controls.
The v10 references are
`legacy/source/Playnite.FullscreenApp/Windows/MainWindow.xaml` and
`legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/Main.xaml`.

Use the arrow keys to move between games, **Previous** and **Next** to change
pages, and **Enter** or **Play** to launch the selected game. Use **Escape**
or **Back to desktop** to return to the desktop library and its previous
selection.

## Living-room controls

Open **Fullscreen** from the desktop library. Use the D-pad to move through
games and controls, A to select, B to go back, and the shoulder buttons to
change pages. In **Game details**, use Up and Down to scroll. **Search** opens
a controller keyboard and also accepts text from a physical keyboard.

Game details also shows badges, sections, and game actions from enabled
plugins that declare fullscreen support. Use Left and Right to focus an
action or link, A to activate it, and B to return to the same selected game.
For Steam games, **Refresh ProtonDB Rating** updates the displayed rating
and reports the result. Online lookups are opt-in under **Plugins & Add-ons**.
Keyboard and mouse users can activate the same controls.

Open **Library actions** to run library-wide commands from enabled fullscreen
plugins, including **Sync Steam Library** and **Sync Heroic Libraries**. Use the
D-pad or Tab to choose an action. Press B or Escape to dismiss the menu without
running a command. When a command runs, its progress and result appear below the
grid. A sync refreshes the current page with the same search and filter, keeps
the selected game if it is still on that page, and returns focus to the grid.
The v10 reference for starting an update from fullscreen is
`legacy/source/Playnite.FullscreenApp/ViewModels/MainMenuViewModel.cs`.

Controller input requires `libSDL3.so.0` in the application's runtime.
Keyboard and mouse work when SDL3 is unavailable. The controller can reconnect
without leaving fullscreen or resetting the current selection.

For a tracked executable launch, fullscreen displays the session status and
restores the launched game when the session ends and the window is active.
For Steam and Heroic URI launches, fullscreen reports the handoff and
restores the launched game when the window regains focus.

## PS5ish port: first slice

In fullscreen, choose **Theme: Grid** to switch to **PS5ish**. The theme shows
a horizontal cover carousel and puts the selected game's artwork behind the
library, with the title and launch controls below. Left/Right selects a game,
and the shoulder buttons still change pages. Games without artwork show their
titles over the theme's background. Choose **Theme: PS5ish** to return to Grid.
The fullscreen choice is saved independently of the desktop theme.

This layout is based on [David Griggs' PS5ish 5.0.3](https://github.com/davidkgriggs/PS5ish/tree/c0659d82058f22b98d4df0545a38904c8a2530fa)
(`source/Views/Main.xaml`, `source/DerivedStyles/ListGameItemTemplate.xaml`).
It uses the repository's Avalonia controls, fonts, and library artwork. The
upstream [MIT license](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/LICENSE)
covers its source; this slice does not include upstream images, fonts, or audio.
The upstream game-details layout, additional navigation and settings views,
video/ambient audio, and extra metadata/trophy integrations have not been ported.

### Adding another native fullscreen theme

Register a stable ID and label in `FullscreenTheme.BuiltIns`. Point it at
the named items panel and tile data template in `FullscreenLibraryWindow.axaml`.
Declare the grid column count for grid navigation, or leave it unset for a
horizontal carousel. An optional palette resource dictionary enables the
artwork backdrop and selected-game summary, with colors scoped to the fullscreen
window. Theme changes keep the same list, selected item, and action handlers;
theme code does not need to implement Play, sync, search, or controller input.
Cover and backdrop images use the bounded library artwork loader and are
cancelled when the selection or tile changes.

The v10 fullscreen shell reference is
`legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/Main.xaml`.
These registrations are compiled into the application; desktop theme packs
still cannot supply fullscreen layouts.
