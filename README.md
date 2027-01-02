# Watchlist for Jellyfin

**Watchlist turns Jellyfin Favorites into a per-user watchlist.** Star a movie,
series, or season anywhere in Jellyfin and the plugin removes it from Favorites
when you finish it. Star a finished item again and, if it is still fully
watched, the plugin clears its played state so the rewatch starts clean.

There is no separate list, database, custom page, or client modification. The
native star button and Favorites page you already have become the watchlist,
and the plugin runs entirely on the server.

## Why Favorites?

Jellyfin has no native watchlist, and the usual alternatives do not work
cleanly on every client:

- **Playlists** cannot hold a series as a single entry — adding a show expands
  it into episodes, and playlist editing is inconsistent on TV and mobile.
- **A custom watchlist page** would only work in the web client unless every
  client app was modified.

Favorites is native, per-user, and available on all official clients. Starring
is a single tap, a series stays one entry, and playback is reported to the
server, so cleanup works no matter which client you watched on. The one
tradeoff: the list is still labeled **Favorites** in your clients. The plugin
gives it watchlist behavior but cannot rename it.

## How it works

1. Star a movie, series, or season with the favorite button.
2. Find it later under **Favorites**.
3. Watch it normally. The plugin removes it from Favorites when you complete it.
4. Star a finished item again to rewatch it. If it is still fully watched, its
   played state is cleared for you (see [Rewatch](#rewatch-reset)). Re-adding
   an airing item never clears anything — it just resumes tracking.

No plugin UI is needed for day-to-day use. Settings live under
**Dashboard → Plugins → Watchlist** (click the Watchlist card or its Settings option).

> **Important:** the plugin only removes an item when it observes a completion
> *transition*. Something you star **after** already finishing it is kept, so
> favoriting old, already-watched items is safe. Star before you watch — or
> re-add an item the plugin itself removed, which starts a rewatch.

## Requirements

- Jellyfin **12.2** (plugin ABI `12.2.0.0`, `net10.0`)
- .NET 10 SDK, only if you build from source

## Installation

### Installing From Repository (Recommended)

Copy this manifest URL:

```text
https://raw.githubusercontent.com/JasonXiao127/jellyfin-watchlist/main/manifest.json
```

1. In **Dashboard → Plugins → Repositories**, click `+`.
2. Give the repository any name and paste the URL above into `URL`.
3. Save, then open the **Catalog** and find **Watchlist** under **General**.
4. Click **Install**, then **Restart Jellyfin**.
5. Return to **Dashboard → Plugins** and verify **Watchlist** shows as `Active`.

The repository URL always serves the latest tagged release on `main`, so future
updates appear in the Catalog automatically.

### Installing manually

Use this for a local build or a release ZIP:

1. Download `Watchlist_<version>.zip` from GitHub Releases or build locally
   (see [Building from source](#building-from-source)).
2. Stop Jellyfin.
3. Copy `Jellyfin.Plugin.Watchlist.dll` into `{data directory}/plugins/Watchlist/`
   (create the folder if needed). The release ZIP also contains a `meta.json`;
   repository installs use it, a manual install only needs the DLL.
4. Restart Jellyfin and confirm **Watchlist** is listed under
   **Dashboard → Plugins**.

## Configuration

Open **Dashboard → Plugins → Watchlist** (click the Watchlist card or its Settings option):

| Setting | Default | What it does |
| --- | --- | --- |
| **When should a series be removed?** | Ended + fully watched | The series completion mode (see [Series](#series)). |
| **Wait for airing shows and seasons to finish airing** | On | Keep a complete series/season in Favorites while it still has unaired or announced future episodes. Caught up mode series are exempt. |
| **Remove movies when played** | On | Remove a favorite movie when it transitions to played. |
| **Remove series when complete** | On | Remove a favorite series per the completion mode. |
| **Remove seasons when fully watched** | On | Remove a favorite season when every eligible episode is played. |
| **Remove favorited seasons when their series is added** | On | Starring a whole series removes any already-favorited seasons of that series from Favorites. Only runs when **Remove series when complete** is enabled. Does not write a rewatch tombstone or touch exempt seasons; favoriting a season afterward is still allowed. |
| **Start a rewatch when a removed item is re-added** | On | Clear played state and resume positions for the re-adding user. Never fires for airing items. |
| **Ignore season zero specials** | On | Specials do not block series completion. A directly favorited season zero is always evaluated literally. |
| **Treat a missing series status as ended** | Off | Only affects Ended + fully watched mode. |
| **Exempt tag** | `keep-favorite` | Items with this tag are never auto-removed. Leave empty to disable. |
| **Run startup and daily reconciliation** | On | Startup/daily safety-net scans. Turning it off also disables the cleanup task, including manual runs; real-time events still work. |
| **Test mode: log removals without changing favorites** | Off | Log what would be removed or reset without changing Favorites. |

Changing a completion rule (mode, specials, or unknown-status handling)
re-baselines stored series observations on the next scan — it never removes
existing favorites retroactively. Movie and season tracking is unaffected, and
toggling removal on/off never erases tracking.

## How completion works

### Movies

A favorite movie is removed when it transitions to played. A movie that was
already played when you starred it is kept — unless you explicitly mark it
unplayed and replay it, which resets its baseline.

### Series

| Mode | Removes the series when |
| --- | --- |
| **Ended + fully watched** (default) | Jellyfin marks the series `Ended` and every eligible episode is played. Catching up on an ongoing show does not remove it. |
| **Caught up** | Every currently available eligible episode is played, even if more are coming. This mode ignores the airing guard. |
| **Latest season watched** | Every eligible episode of the newest season is played; earlier seasons are ignored. If that newest season has unaired or announced episodes, the airing guard keeps the series while it is on. |

### Seasons

A favorite season is removed when every eligible episode in that season is
played. Directly favorited season zero is evaluated literally even when
**Ignore season zero specials** is on. A season with unaired or announced
future episodes stays until they air while the airing guard is on.

**Eligible episodes** are episodes that exist in the library (not missing or
virtual), have already aired, and are not season zero specials unless that
setting is off. Latest-season mode always ignores season zero. Missing
episodes never block completion, and unaired episodes never count as watched —
except that in latest-season mode a newest season with no aired episodes yet
(including announced seasons with only placeholder episodes) is *not* complete;
the plugin never falls back to an older season.

Adding a whole series also removes any already-favorited seasons of that series
(without triggering a rewatch tombstone), but only when **Remove series when
complete** is enabled. Explicitly favoriting a season afterward is still allowed
and will not be cleaned up by later scans.

### Only transitions remove items

This rule keeps the plugin predictable:

- **Added while incomplete → removed on completion.** This is the normal path.
- **Added while already complete → kept.** First-time favorites of old movies
  and shows are safe. Re-starring (or rating) a completed item that the plugin
  never removed only re-baselines it; it never removes it.
- **New content re-arms removal.** New episodes or a new season can remove the
  series again when finished. Unplaying and replaying the *same* episodes does
  not re-arm a kept series (movies are the exception above).
- **Shrinking content never removes.** If episodes disappear (offline share,
  deleted files), the baseline is preserved and nothing is removed.
- **Manual unfavorite clears tracking.** If the plugin auto-removed an item, a
  tombstone is kept for 90 days (pending rewatch resets do not expire) so a
  later re-add can be recognized.
- **Edge case:** if you favorite a series and finish it within the same few
  seconds, the favorite may be recorded after the completion and the series
  kept until new content arrives. Movies do not have this race.

### Airing guard

With **Wait for airing shows and seasons to finish airing** on, a complete
series or season stays in Favorites while its evaluated scope has an episode
premiering in the future — judged by episode premiere dates the plugin can
see, including announced future seasons that only have virtual or missing
placeholders so far.

- Applies to **Ended + fully watched**, **Latest season watched**, and
  favorited seasons in every mode. **Caught up** series removal is exempt by
  design.
- A blocked item is baselined as complete for its aired content, with no
  removal tombstone. The next aired episode re-arms removal when watched.
- A series re-added while its status is `Continuing` or `Unreleased` is also
  treated as airing, even between seasons with no known future date. Season
  re-adds only look at their own season.
- Turning the guard off does not retroactively remove kept items; they remove
  on their next completion transition.
- A future season with no episode records at all is invisible to Jellyfin and
  cannot block removal. When the guard keeps an item, the server log names the
  blocking episode and its premiere date.

### Rewatch reset

When the plugin auto-removes a finished favorite and you add the same item back
while it is still fully watched, the plugin clears its played state for you —
no manual unmarking of every episode. Only finished items reset; re-adding an
airing series or season just resumes tracking.

| Re-added unit | Resets when | Scope |
| --- | --- | --- |
| Movie | It is still played | That movie |
| Season | Every eligible episode in the season is still played | That season only |
| Series | Every eligible episode across **all** seasons is still played | The whole series |

- The reset only follows an auto-removal by the plugin. A first-time favorite
  of an already-watched item is kept, and an offline re-add the plugin missed
  is baselined as complete and kept, not reset.
- A series removed under **Latest season watched** while earlier seasons are
  incomplete will **not** reset on re-add. Favorite that season instead; the
  log names it.
- If new content arrived after removal, there is no reset — tracking resumes
  and completing the new content can remove it again.
- Only the user who re-adds the item is reset. A series/season reset cascades
  to episodes and clears resume positions; external trackers (Trakt, Kodi sync)
  see the unplay events.
- The exempt tag and disabled auto-removal skip the reset. In test mode the
  reset is only logged and retried by the next scan after test mode is off; if
  you start watching before that retry, the pending reset is dropped so new
  progress is never wiped.

Disable it with **Start a rewatch when a removed item is re-added**.

### Keeping an item forever

Add the tag `keep-favorite` (configurable) to a movie, series, or season to
prevent it from ever being auto-removed. Tags are edited from the item's
metadata page. Removing the tag later does not retroactively remove an
already-complete item: it is re-baselined as complete and kept until new
content or another transition.

## Scheduled cleanup

Real-time events handle normal playback and manual "mark played" actions. As a
safety net, a startup scan, a daily task (03:00 local server time by default),
and library-change reconciliation catch missed events, metadata changes such
as a series becoming `Ended` after it was watched, and items unfavorited while
the server was down. If queued playback/favorite events are ever dropped, a
forced reconciliation is scheduled even when reconciliation is turned off so
observable state can still be caught up; ordering that existed only in the
dropped event (for example a dropped re-add) follows the offline-re-add rules.

Run a scan on demand from **Dashboard → Scheduled Tasks → Watchlist cleanup**.
The schedule can be changed like any other Jellyfin task. Note that with
**Run startup and daily reconciliation** off, manual runs are disabled too —
re-enable it to run one.

## State and upgrades

The plugin keeps a small observation file at
`{data directory}/data/watchlist/state.json`. Favorites themselves are always
the source of truth. Corrupt state files are preserved as
`state.json.corrupt-<timestamp>-<id>` and recovered from `state.json.bak` where
possible, rather than being silently wiped.

Upgrading to 0.3.0 migrates state to schema v2 (season tracking + removal
tombstones). Existing season favorites are kept once as already complete, then
tracked. Items the plugin removed before the upgrade have no tombstones and
will not reset retroactively. **Do not downgrade below 0.3.0 against a v2 state
file** without deleting it first (see [Troubleshooting](#troubleshooting)).

## Building from source

Requires the .NET 10 SDK:

```bash
dotnet restore Jellyfin.Plugin.Watchlist.sln
dotnet build Jellyfin.Plugin.Watchlist.sln -c Release
dotnet test Jellyfin.Plugin.Watchlist.sln -c Release
dotnet publish Jellyfin.Plugin.Watchlist/Jellyfin.Plugin.Watchlist.csproj \
  -c Release -o artifacts/Watchlist
```

To install manually, copy `Jellyfin.Plugin.Watchlist.dll` from
`artifacts/Watchlist/` (or copy the folder contents) into
`{data directory}/plugins/Watchlist/`. CI also enforces `dotnet format --verify-no-changes`,
build-metadata cross-checks (`scripts/check-build-yaml.py`), and a coverage
floor — worth running locally if you touch formatting-adjacent code or release
metadata.

Releases are cut by tagging `v<version>` (matching `build.yaml`); the release
workflow builds the ZIP, publishes the GitHub release, and updates
`manifest.json` on `main`, which is what the repository install serves.

## Troubleshooting

Plugin decisions are logged under the `Watchlist` logger in the Jellyfin server
log (**Dashboard → Logs**). Useful filters: `Watchlist:` for normal operations,
`Watchlist dry run:` in test mode, `still airing` /
`could not verify the airing state` for guard decisions, and
`reconciliation finished` for the end-of-scan summary.

**"Why wasn't this removed?"**

- It was already complete when you starred it. Only a completion *transition*
  removes an item — star before watching, or use a rewatch reset.
- Test mode is on: removals are only logged.
- **Run startup and daily reconciliation** is off and the event was missed:
  re-enable it and run the Watchlist cleanup task.
- The item (or its series, for a season) carries the exempt tag.
- In **Ended + fully watched** mode the series status is missing or not
  `Ended`: enable **Treat a missing series status as ended** or switch mode.
- The airing guard is keeping it (check the log), or automatic removal for
  that item type is turned off.

**Resetting tracking state:** stop Jellyfin and delete
`{data directory}/data/watchlist/state.json` (and `state.json.bak` if present).
Favorites are untouched; every favorite is then treated as a first sighting
and already-complete items are kept.

**Uninstalling:** remove the plugin via **Dashboard → Plugins → Watchlist →
Uninstall**, or delete its folder under `{data directory}/plugins/`. Favorites
and played state are left exactly as they are; optionally delete
`{data directory}/data/watchlist/` to remove the tracking state too.

## Limitations

- The list is still called **Favorites**; the plugin cannot rename it without
  client changes.
- Favorites is a general Jellyfin feature, and this plugin deliberately changes
  its meaning for completed items. Use the exempt tag or disable automatic
  removal if you keep favorites for other reasons.
- Rewatch resets clear played badges and resume positions for the re-adding
  user, and external trackers see the unplay. Re-adding an airing item never
  resets.
- A series with no metadata status cannot complete in **Ended + fully watched**
  mode unless **Treat a missing series status as ended** is enabled.
- Season zero specials are ignored by default for series (except a directly
  favorited season zero). Missing and unaired episodes never count as watched,
  but unaired episodes can keep an otherwise complete item favorited while the
  airing guard is on.
- The plugin only reacts to play state reported to Jellyfin. Direct file
  access, or a client that never reports playback, cannot be observed.
- If you unfavorite everything while the server is down and re-favorite an
  already-played item before the first post-startup scan, a stale baseline can
  be resurrected and the item removed. Unfavoriting while the plugin is running
  is not affected.

## License

GPL-3.0. See [LICENSE](LICENSE).
