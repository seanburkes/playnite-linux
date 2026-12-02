# Fullscreen library preview

The desktop library exposes **Fullscreen** alongside its usual library controls. Fullscreen
starts on **Filter: Installed** and switches to **Filter: All** on the first press of
**Filter**. The v10 references are
`legacy/source/Playnite.FullscreenApp/Windows/MainWindow.xaml` and
`legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/Main.xaml`.

Use the arrow keys to scroll continuously across all matching games, **PageUp**/
**PageDown** to jump by a fixed stride, **Home**/**End** to jump to the first or
last game, and **Enter** or **Play** to launch the selected game. Use **Escape**
or **Back to desktop** to return to the desktop library and its previous
selection.

## Living-room controls

Open **Fullscreen** from the desktop library. Use the D-pad to scroll smoothly
through all games and controls without pagination, A to select, B to go back,
and the LB/RB shoulder buttons to jump by a fixed stride (5 games in the PS5ish
carousel, 2 rows / 8 games in the Grid). The footer shows the selected position
and total count beside **Play**. In **Game details**, use Up and Down to scroll.
**Search** opens a controller keyboard and also accepts text from a physical
keyboard.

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
grid. A sync refreshes the full filtered list with the same search and filter,
keeps the selected game if it is still in the list, and returns focus to the grid.
The v10 reference for starting an update from fullscreen is
`legacy/source/Playnite.FullscreenApp/ViewModels/MainMenuViewModel.cs`.

Controller input requires `libSDL3.so.0` in the application's runtime.
Keyboard and mouse work when SDL3 is unavailable. The controller can reconnect
without leaving fullscreen or resetting the current selection.

For a tracked executable launch, fullscreen displays the session status and
restores the launched game when the session ends and the window is active.
For Steam and Heroic URI launches, fullscreen reports the handoff and
restores the launched game when the window regains focus.

## PS5ish port: first slices

In fullscreen, choose **Theme: Grid** to switch to **PS5ish**. The theme shows
a continuous horizontal cover carousel with scaled selected-tile emphasis, a top filter preset bar (**Installed**, **All**, **Favorites**) alongside the local clock, the selected game's artwork backdrop with quick metadata stats (playtime, last played, release year), primary **Play** / **`•••` Game details** controls, and a contextual controller hint bar. Left/Right scrolls
smoothly across the whole library without pages, and LB/RB jump 5 games at a
time. Games without artwork show their titles over the theme's background.

Selecting **Game details** in **PS5ish** opens a dedicated full-window Game
Details screen over the selected game's artwork, hiding the library header and
carousel while presenting title, source/status, release year, playtime, last
played, a structured metadata card (publishers, developers, full release date,
platforms, genres, series, bounded tags with `+N more`, completion status, and
critic/community/user scores, collapsing rows with no data), **Play**, plugin
commands/badges/sections, a plain-text formatted description, and **Back to
library**. Use Left/Right to move focus across **Play**, plugin commands/links,
and **Back to library**, Up/Down to scroll, A to activate, and B, Escape, or
**Back to library** to return to the carousel on the same game. Choose
**Theme: PS5ish** to return to **Grid**. The fullscreen choice is saved
independently of the desktop theme.

### Rich metadata and description formatting

Both **PS5ish** hero chrome and dedicated **Game details** read the metadata
tables the SQLite library already stores (`genre`, `company`, `platform`,
`series`, `tag`, `category`, and `completion_status`) once per page load without
schema changes or per-selection SQLite queries:

- The **PS5ish** hero displays a concise metadata line under the title (source,
  install status, first platform, up to two genres, and first series, omitting
  empty parts) alongside the quick-stats card and **Play** / **`•••` Game
  details** / **Game menu** actions.
- Dedicated **Game details** displays a read-only structured metadata card for
  **Publishers**, **Developers**, **Release Date**, **Platforms**, **Genres**,
  **Series** (each multi-value list capped at four items with a `+N more`
  suffix), **Tags** (capped at eight items with a `+N more` suffix),
  **Completion Status**, and **Scores**. Rows with no data collapse, and sparse
  games hide the card entirely.
- Game descriptions in both **PS5ish** and **Grid** details pass through
  `DescriptionTextFormatter`, which converts stored HTML paragraphs, line
  breaks, list items, and common entities into bounded plain text without a
  WebView or raw HTML rendering.
- All metadata text is read-only and carries semantic `AutomationProperties.Name`
  values without changing **Grid** or **PS5ish** keyboard and controller focus
  order.

This layout is based on [David Griggs' PS5ish 5.0.3](https://github.com/davidkgriggs/PS5ish/tree/c0659d82058f22b98d4df0545a38904c8a2530fa)
(`source/Views/Main.xaml`, `source/DerivedStyles/ListGameItemTemplate.xaml`,
[`source/Views/GameDetails.xaml`](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/source/Views/GameDetails.xaml),
[`source/Views/GameMenu.xaml`](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/source/Views/GameMenu.xaml),
[`source/Views/ActionSelection.xaml`](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/source/Views/ActionSelection.xaml))
and v10's `legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/GameDetails.xaml`
and `legacy/source/Playnite.FullscreenApp/ViewModels/GameMenuViewModel.cs`.
It uses the repository's Avalonia controls, fonts, and library artwork. The
upstream [MIT license](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/LICENSE)
covers its source; this slice does not include upstream images, fonts, or audio.

### Main menu and fullscreen settings

Press the top-bar **Menu** button, **F1**, or the controller **Start** button to open
the right-docked **Main menu**. Its rows, in order, are **Select random game**,
**Library actions**, **Settings**, **Switch to desktop**, and **Exit Playnite**.
**Select random game** picks uniformly from the active filtered list and is disabled
when that list is empty. **Library actions** opens the existing plugin actions sheet.
**Switch to desktop** closes fullscreen, and **Exit Playnite** asks the desktop host to
close the application; **Switch to desktop** is refused while this window holds a tracked
game launch, and **Exit Playnite** asks for confirmation when any tracked game session is
active. Destructive OS power actions are not part of this menu.

**Settings** opens the right-docked **Fullscreen settings** sheet. Choose the
**Grid** or **PS5ish** theme, toggle **Show clock**, choose the **System**,
**12-hour**, or **24-hour** clock format, toggle **Show controller hints**, toggle
**Show quick stats**, or **Reset to defaults**. Every change applies immediately
without restarting; clock, hint-bar and quick-stats visibility apply to the PS5ish
showcase chrome they belong to. While either sheet is open, the library chrome is disabled, and
Tab or the D-pad stays inside the sheet. **B**, **Escape**, or **Back** returns
Settings to the Main menu and then the Main menu to the game list, restoring focus to
the invoking control or the selected game.

The settings persist in plugin host state under `playnite.host.state` in the
`plugin-settings` folder, independently of the desktop theme and v10 settings:
`theme.fullscreen.active` (the existing theme choice), `fullscreen.clock.show`,
`fullscreen.clock.format` (`system`, `12h`, or `24h`), `fullscreen.hints.show`, and
`fullscreen.quickStats.show`. Missing or malformed values fall back to the defaults
(clock shown with the system format, hints and quick stats shown, Grid theme) instead
of failing the fullscreen window.

### Quick Access

Press the top-bar **Quick access** button, **Q**, or the controller guide button to open
the right-docked **Quick access** sheet. Its host-owned rows appear in this order:
**Now Playing** only while an active tracked game session exists, **Notifications**
with the current unread count, and **Library Actions** while no tracked launch owns the
shared operation slot (the row is omitted at the same times the chrome action is
disabled). Choosing a row closes Quick Access and opens the existing Game status overlay, Notifications drawer, or Library
Actions sheet. **B**, **Escape**, or the target's close action returns to Quick Access
with focus on the row that opened it; **B** or **Escape** from the sheet returns to the
library with the previous game selected and the invoking focus restored. If a target
disappears while open, such as the tracked session ending during Game status, its route
is dropped and focus returns to the library instead of staying on a hidden control.
D-pad, Tab, A/Enter and B/Escape follow the same rules in Grid, PS5ish and Compact; the
theme only presents the host-owned sheet.

Press **Game menu** (or **M** / **Menu** on a selected game in either **Grid** or
**PS5ish**) to open the centered Game Options sheet offering **Play** (or **Play…**
and any custom non-play file actions), **Game details**, **Add/Remove from
favorites**, **Hide/Unhide game**, and source-matched game plugin commands.
When a game defines multiple executable play actions, choosing **Play** or **Play…**
opens the Action Selection sheet so you can pick the action to run; **B** or
**Escape** returns cleanly to Game Menu or the game list. Video/ambient audio and
extra metadata/trophy integrations have not been ported.

### Game status, confirmation and search keyboard

A tracked executable launch opens a full-window **Game status** overlay over the library,
matching the PS5ish [`source/Views/GameStatus.xaml`](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/source/Views/GameStatus.xaml)
role. It shows the game's cover art through the same bounded artwork loader as the carousel,
the game title, and the live session state reported by
`DesktopGameSessionManager.SessionUpdated` — **Starting…**, **Running…** (or **Running
(degraded)**), **Stopping…** — with the elapsed playtime counted from the last session update
while the session is running. A tracked non-play file action shows **RUNNING ACTION** instead of
**NOW PLAYING**. Focus starts on **Hide overlay** so an accidental **A**/Enter never stops a
running game; **Left**/**Right**/**Tab** moves between **Hide overlay** and **Stop game**,
**A**/Enter activates the focused button, and **B**/**Escape** hides the overlay without
touching the session. Pressing the controller **Start** button or **F1** while the overlay is
hidden brings it back, so **Stop game** stays reachable for the rest of the session. **Stop
game** calls the session manager's manual stop, is disabled and relabelled **Stopping…** while
the stop is pending, and ignores repeated activation; a stop requested while the process is
still spawning stays pending and is retried once the session reports running instead of
dropping the request. Hiding leaves the session running; the overlay dismisses itself when the
session completes, releases the cover bitmap through the artwork lifecycle, and restores the
previous selection and focus. Closing the window disposes the cover and detaches the session
subscription.

Destructive choices use a reusable centered **Confirmation** overlay with a title, a message,
**Cancel** (the default focus) and a confirm button, modelled on PS5ish
[`source/Views/MessageBox.xaml`](https://github.com/davidkgriggs/PS5ish/blob/c0659d82058f22b98d4df0545a38904c8a2530fa/source/Views/MessageBox.xaml)
and the v10 `legacy/source/Playnite.FullscreenApp/Windows/MessageBoxWindow.xaml.cs`
and `legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/MessageBox.xaml`
dialog role. It traps controller and Tab focus, **B** or **Escape** cancels, and cancelling
restores focus to the control that opened it without changing anything. **Reset to defaults** in
**Fullscreen settings** always asks first, and **Exit Playnite** asks while any tracked game
session is active — for example one started from the desktop library — instead of silently
refusing; confirming stops that session before the application exits. **Switch to desktop**
stays unavailable while this window holds a tracked launch.

**Search** now opens a framed card holding the query field, the D-pad letter and digit grid,
the **Space**, **Backspace**, **Clear**, **Apply search** and **Cancel** actions, and a second
action row with **Caps: Off/On**, `-`, `'` and `:`. The Caps toggle relabels the letter keys
between lowercase and uppercase and types what it shows, matching the v10 `TextInputWindow`
keypad; the punctuation keys append their literal character and Caps returns to off whenever
the keyboard closes. Typing, controller navigation and apply/cancel keep the existing focus
order: keys first, then the action row, then the Caps and punctuation keys, with Down and Up
moving between the two action rows.

### Adding another native fullscreen theme

Register a stable ID, label and host tokens in `FullscreenLayoutCatalog`. The registry
validates the descriptor and `FullscreenTheme.BuiltIns` projects it; a descriptor names an
existing list kind (`grid`, `carousel` or `vertical-list`), a details kind, and the named items
panel, tile template, optional palette and optional details `ControlTemplate` already declared
in `FullscreenLibraryWindow.axaml`. Declare a grid column count for grid navigation, or leave
it unset for a horizontal carousel or vertical list. Optional standard/compact/wide variants
carry the breakpoints and list-width bounds the host applies; an unknown kind, variant or token
falls back to Grid rather than guessing. An optional palette resource dictionary enables the
artwork backdrop and selected-game summary, with colors scoped to the fullscreen window. An
optional details template (with `PART_ContentPresenter`) supplies a dedicated Game Details
layout while `FullscreenLibraryWindow` retains ownership of **Play**, plugin commands and
slots, status updates, Back/Escape, and controller focus. Theme changes keep the same list,
selected item, and action handlers; theme code does not need to implement Play, sync, search,
or controller input. Descriptors are data only and cannot carry XAML, converters, includes,
callbacks or user code. Cover and backdrop images use the bounded library artwork loader and
are cancelled when the selection or tile changes.

The v10 fullscreen shell reference is
`legacy/source/Playnite.FullscreenApp/Themes/Fullscreen/Default/Views/Main.xaml`.
These registrations are compiled into the application; desktop theme packs
still cannot supply fullscreen layouts.
