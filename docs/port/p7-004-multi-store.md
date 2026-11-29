# Multi-Store Library Ecosystem: Heroic Sync, Unified Store Filtering, Store Badges, and Safe Launch (`p7-004`)

Extends the desktop library (`src/Playnite.Desktop/p7-004/`) to discover and reconcile local Heroic Games Launcher libraries (Epic/Legendary, GOG, Amazon/Nile), filter libraries by store source using `FilterSettings.Library`, surface store badges across cards, list rows, and details, contain Heroic local artwork under verified config roots, and dispatch Heroic launch URIs safely with custom `File` action priority intact.

## Title and metadata ownership

**Title Preferences** sets the source used by entries that follow the library preference.
Existing entries keep their saved title by default. New imports display the store title
until a personal title is available or a linked source takes precedence.

**Choose Title Source** lets you edit a personal title, use a store title, or inherit the
library preference. Search another synced store to link its title to the current entry.
Links affect only the title. Each entry keeps its own store identity, installation state,
and launch actions. Use **Remove link** to disconnect a source.

Steam and Heroic refresh their own title candidates. Heroic can refresh imported cover art
and descriptions while those fields still match the previous import. The details pane
shows the source for those fields and marks a manual installation override. The collection
picker uses the library's existing categories and combines with the store and quick filters.

## v10 references

- `legacy/source/PlayniteSDK/BuiltInExtensions.cs`
- `legacy/source/Playnite/Database/GameDatabase_Filters.cs`
- `legacy/source/Playnite/Settings/FilterSettings.cs`
- `legacy/source/Playnite.DesktopApp/Themes/Desktop/Default/Views/FilterPanelView.xaml`

## Behaviour contract

- **Canonical store catalog (`StoreCatalog.cs`):**
  - Maps built-in Playnite v10 store GUIDs (`Steam`, `Epic`, `GOG`, `Amazon`, `itch.io`, `Battle.net`, `Humble`) without introducing runtime store-plugin dependencies or modifying `Playnite.Core` or `Playnite.Steam`.
  - Validates Heroic launch identifiers (`[A-Za-z0-9._-]+`, max length 128, rejecting `.`, `..`, and path separators) before formatting the `heroic` launch URI (`legendary`, `gog`, `nile`).
- **Bounded off-UI-thread Heroic library sync (`HeroicLibrarySyncService.cs`):**
  - Discovers Heroic configuration directories strictly under `XDG_CONFIG_HOME`, user `.config/heroic`, and Flatpak `com.heroicgameslauncher.hgl` config locations with segment-by-segment symlink canonicalization.
  - Reads local Epic (`legendaryConfig/legendary/installed.json`, `store_cache/legendary_library.json`), GOG (`gog_store/installed.json`, `store_cache/gog_library.json`, with `gog_store/library.json` compatibility), and Amazon (`nile_config/nile/installed.json`, `nile_config/nile/library.json`) metadata through `LinuxBoundedFileReader` (8 MiB limit) with `MaxDepth = 32` JSON parsing, skipping DLCs and invalid entries, and reading zero credential/token files.
  - GOG installed records without a title use their validated install-directory name. Heroic's local catalog and URL-hash artwork cache take precedence; an empty `{}` `store_cache/gog_library.json` or `gog_store/library.json` object is treated as an empty catalog rather than a parse error. Only missing titles/covers trigger an unauthenticated, bounded GOG product lookup and image download, cached under the library data directory. Fallback processes at most 24 products per sync (prioritizing installed entries and fallback-named entries first) with four requests in flight; missing/error responses are delayed before retry, and network errors leave local discovery usable.
  - Public fallback uses `https://api.gog.com/products/{id}?locale=en-US` without credentials. GOG does not publish a stability contract for this endpoint, so failures stay non-fatal and Heroic remains the preferred source.
  - Reconciles discovered entries atomically in SQLite, marking games uninstalled only for stores whose installed manifest parsed cleanly and preserving custom `GameActions`, `Playtime`, `PlayCount`, `LastActivity`, `Favorite`, `Hidden`, `UserScore`, and user-owned artwork. When an existing GOG entry still displays its numeric `GameId` without an explicit user title override and has a stored or synced provider title, both `LibraryViewModel.LoadAsync` and Heroic sync restore the provider title without locking out future manual edits.
- **Unified store filtering, badges, Heroic artwork, and safe launch (`LibraryViewModel.cs`, `LibraryGridView.axaml*`, `LibraryTheme.axaml*`, `LibraryArtworkLoader.cs`, `HeroicPlayRequest.cs`, `GameLaunchPlanner.cs`):**
  - `SourceCombo` filters by `All stores`, `Steam`, `Epic`, `GOG`, `Amazon`, and `Custom` (`Guid.Empty`) via `FilterSettings.Library` composed with quick filters (`Installed`, `Uninstalled`, `Hidden`, `Favorite`), while preserving exact `QueryStatus` text when `SourceFilter == LibrarySourceFilter.All` and resetting to `All` via `ClearFiltersButton`. Interactive desktop sessions open with the `Installed` quick filter active (synced with the left-hand sidebar rail) and apply `Margin="16,12"` around `LibraryGridView` for breathing room between the sidebar and main view.
  - Cards and list rows display subtle store pills while `LibraryArtworkLoader` allows local cached Heroic cover files and app-managed GOG artwork strictly inside canonical roots (rejecting `..`, uncached remote URLs, and symlink escapes).
  - Installed Heroic games launch via `xdg-open` argv vector with a 10-second confirmation timeout, while any user-configured `File` play action takes priority over store URI launch.

## Smoke verification

- `tests/Playnite.Smoke.Tests/p7-004/MultiStoreExperienceSmokeTests.cs`:
  - `StoreCatalog_and_HeroicPlayRequest_validate_ids_build_uris_and_handle_opener_outcomes`
  - `HeroicLibrarySyncRunner_discovers_all_stores_skips_dlc_and_symlink_escapes_and_preserves_user_data`
  - `HeroicLibrarySyncRunner_handles_missing_root_and_partial_manifest_failures_without_wiping_stores`
  - `LibraryGridView_filters_by_store_displays_store_badges_syncs_heroic_and_clears_filters`
  - `Heroic_game_launches_via_uri_and_respects_custom_file_action_override_and_artwork_containment`
  - `HeroicGog_sync_uses_public_metadata_when_heroic_catalog_and_art_cache_are_missing`
  - `HeroicGog_public_metadata_fallback_observes_cancellation`
  - `HeroicGog_public_title_survives_artwork_failure`
  - `HeroicGog_artwork_cache_rejects_external_directory_symlinks`
  - `HeroicGog_repairs_placeholder_numeric_titles_on_load_and_sync_without_overwriting_user_edits`
  - `HeroicGog_empty_library_cache_object_does_not_report_parse_error`
  - `HeroicGog_fallback_prioritizes_installed_games_before_uninstalled_entries`
  - `Desktop_defaults_to_Installed_filter_switches_to_All_on_clear_and_keeps_sidebar_spacing`
