# p7-004 fullscreen News feed

Opt-in, fixed-feed gaming news for the fullscreen shell. One host-configured HTTPS feed, no
user-supplied URLs, no images, no article bodies and no WebView.

## Feed and setting

| Item | Value |
| --- | --- |
| Setting | `fullscreen.online.news.enabled` under `PluginHost.HostStatePluginId` (default off) |
| Provider | built-in `SteamNewsFeedProvider` (`playnite.builtin.newsfeed`) |
| Endpoint | `https://store.steampowered.com/feeds/news.xml` |
| Cache | 30 minutes, keyed by provider identity and parser version |
| Request | 4 s deadline, no redirects, one shared in-flight fetch |
| Response | 1 MiB cap, 20 displayed items, 100 parsed items |
| XML | DTDs prohibited, no `XmlResolver`, no entity expansion, depth 32, 1 Mi chars |

The endpoint is Steam's public RSS 1.0/RDF feed. It was chosen because it is stable and
official, answers over HTTPS, stays small (about 64 KiB), sends `Last-Modified` for
conditional requests, and carries a title, link, date, author and markup summary per item.
It is an all-Steam gaming feed, so the view needs no selected game, no library query and no
user-provided source URL. Item links must be absolute HTTPS URLs with a default port and no
user info; they are handed to the desktop browser explicitly with `httpsOnly: true`.

## Behaviour

- Requests run only on an explicit News view open or Refresh. Tiles, the hero, selection
  changes, search, settings toggles and startup never fetch.
- The Quick Access row is absent whenever the setting is off; enabling is re-read when the
  sheet is rendered. Disabling or Reset to defaults clears the view state.
- Items show title, source, publication age and a short sanitized plain-text summary.
- D-pad/Tab moves between stories and the Refresh/Back actions; A/Enter opens the validated
  link; B/Escape returns to the Quick Access row that opened the view.
- Empty, stale and unavailable outcomes are distinct. Stale content keeps its observation
  age and is labelled Offline; failures never invent articles.
- Grid, PS5ish and Compact share the same host-owned view and focus behaviour.
- No schema change, no new dependency and no startup network call.

## Evidence

Unit coverage: `tests/Playnite.Smoke.Tests/p7-004/SteamNewsFeedProviderTests.cs`.
Headless smoke: `tests/Playnite.Smoke.Tests/p7-004/FullscreenLibrarySmokeTests.cs`
(`News_row_is_absent_while_off_and_opens_a_bounded_feed_when_enabled`,
`News_shows_honest_offline_empty_and_stale_states_with_controller_navigation`).
