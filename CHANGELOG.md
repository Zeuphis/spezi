# Changelog

All notable changes to Spezi. The version is defined once in `Directory.Build.props`.

## Unreleased

- **Trim tab:** cut clips without leaving Spezi. Set start and end, split, and remove scenes from the middle; undo and redo everything. Select clips in the gallery and choose Trim, or add any other video. Zoom with the mouse wheel. Keys: Space, arrow keys (one frame), I, O, S, Del, Ctrl+Z, Ctrl+Y, Ctrl+S.
- **Audio tracks in the Trim tab:** game, voice and microphone each have their own waveform. Click a symbol to turn a track off, right-click for its volume. The full mix is rebuilt to match. Other videos show the tracks they have.
- **Fast or exact:** cutting only start and end copies the video without quality loss; it can begin up to about two seconds earlier, and the exact amount is shown before saving. "Exact cut", and every removed scene, encodes the video again.
- **Nothing gets lost:** the original is never edited. Every step is stored at once and comes back after a crash. Saving runs in its own low-priority process, and a replaced original goes to the Recycle Bin only after the new file is complete and checked.
- **Large window:** from about 900 pixels the pages use the whole width: a replay banner with levels above your clips, game folders and clip details in the gallery, a section menu in the settings. The small window looks as before.
- **Separate audio tracks are on by default** and are now named in the file (Game, Voice, Mic). You can switch them off under Settings › Audio.
- **Fixed: clips more than an hour long with a frozen picture.** If the graphics driver stopped delivering pictures, Spezi kept collecting sound and saved it behind an old picture. Spezi now notices within about five seconds, restarts the picture by itself and tells you; replay and recording continue. A clip can no longer be longer than the replay length.
- **Fixed: frozen displays while a tooltip was open.** Hovering a button could stop the clock and level meters until the tooltip closed.
- **Beta versions:** Settings › Background › "Get beta versions" offers new features early. Without it only finished versions are offered. Beta builds keep getting betas and later the finished version.
- **Updates without the wizard:** "Update" downloads with a progress bar, then "Restart" closes Spezi, installs the update into the same folder and starts Spezi again. If the update fails, the previous version starts again.
- **Automatic check twice a day** in addition to the check at startup. Nothing is installed without your click.

## 1.6.0 (2026-12-27)

- **Separate audio tracks (off by default):** Settings › Audio › "Separate audio tracks" saves clips and recordings with several audio tracks for editing. Track 1 is always the full mix, so players and the Discord export sound as before. Apps or system audio, voice chat (Discord, TeamSpeak) and the microphone follow as their own tracks. The last track repeats the full mix without using extra space, because Windows players pick the last track. Voice chat needs "Selected apps only", because whole output devices cannot be split. Applies the next time replay or recording starts.
- **Favorites and notes survive a folder change:** switching the clip folder no longer drops the favorites and notes of clips in the previous folder.
- **Cleanup only touches Spezi clips:** "Delete clips older than" and "Limit clip storage" now ignore videos that Spezi did not create, and clips you renamed.
- **Disk space check covers both drives:** recordings are written to the local session folder first, so its drive is now checked too, not only the drive of the clip folder.
- **Lost capture source stops replay too:** when a display or window disappears while replay and a recording run, both stop. Replay no longer keeps recording a frozen picture.
- **Failed start releases the microphone:** if screen capture cannot start, audio capture and encoders are stopped again.

## 1.5.1 (2026-12-11)

- **Audio devices follow Windows:** changing the default output or microphone, unplugging or replugging a headset, or disabling and enabling a device now switches Spezi to the right device automatically, with no restart. Only the affected capture is rebuilt; the replay buffer, the video and per-app capture keep running, and the gap is silence on a continuous timeline. If a device you chose disappears, Spezi falls back to the default and switches back as soon as it returns. A capture that breaks (for example an invalidated device) is retried with a growing delay (1 to 30 s).
- Each switch is logged (`Audio device changed: output -> …`, `Microphone -> …`) and shown as a calm toast, which respects "Quiet during fullscreen". The Settings device lists refresh live. Windows only notifies Spezi on a change: nothing polls.

## 1.5.0 (2026-12-07)

- **Quiet during fullscreen (on by default):** while a fullscreen game or app is in front, Spezi shows no notifications. The message goes to the session log and the tray tooltip instead. Settings › Appearance › "Quiet during fullscreen" turns it off.
- **Clip size on tiles:** gallery tiles show the file size next to the duration (for example `00:42 · 84.6 MB`). Both come from the folder scan and the existing on-disk preview cache, so nothing extra is read on the UI thread.
- **Select several clips:** Ctrl+click or Shift+click tiles (or Ctrl+A) to select clips in the gallery. A bar at the bottom offers Favorite, Open folder and Delete; Delete asks first and moves the clips to the Recycle Bin. Esc clears the selection.
- **Rename and notes:** F2 (or Rename in the clip menu) renames the focused clip; favorites, notes and the cached preview move with it, and a failed rename shows a short message instead of an error. Each clip can have a short note: click "Add a note" under the latest clip or use Edit note in the clip menu. Notes show in the tile tooltip, are found by the search and are stored in `%LocalAppData%\Spezi\clip-notes.json`.
- **Storage:** the gallery footer shows how much space your clips use (for example `42.3 GB used · 318 clips`). New optional size limit (off by default) in Settings › Background › "Limit clip storage" (10–500 GB): after each saved clip and at startup, the oldest clips go to the Recycle Bin until the folder fits again. Favorites are always kept, and every move is logged.
- **Push to talk for the microphone (off by default):** Settings › Audio › "Push to talk" records the microphone only while you hold the chosen key or mouse side button (default: Mouse 4). The key is read once per 20 ms audio block, with a short fade and a 200 ms release tail so words are not cut off. Changes apply live while replay runs.
- **Export GIF and Discord MP4:** right-click a clip to export it as a GIF (last 10 seconds, 15 fps, 480 px wide, looping) or as a Discord MP4 under 10 MB. The bitrate follows from the clip length; very long clips keep their end. Exports run quietly in the background with a progress line and are saved next to the clip. No ffmpeg; uses the built-in Media Foundation encoder.
- **Installer notes:** installer and updater notes no longer name a stale version (1.1.1); the version always comes from Directory.Build.props.

## 1.4.3

- **Smoother clips under GPU load (for example while streaming with OBS):** frames are timestamped on an exact 60 fps grid instead of the moment their conversion finished, so GPU or encoder delays no longer cause uneven frame spacing. When capture falls a whole frame behind, the missed frames are skipped cleanly instead of shifting the timing.
- **Clip diagnostics:** every saved clip writes one line to the session log, e.g. `Clip stats: 3600 frames, 12 dup, 0 dropped (0 late, 0 encoder), max gap 17 ms`. Stopping the pipeline logs the encoder's dropped frames. Nothing is counted on healthy frames, so this costs no extra work.
- **Silent clips fixed:** with "Selected apps only" and "Current game", a game that refuses the process start-time query (protected or elevated) was skipped without any message, so the clip got an empty audio track. Spezi now attaches by process ID anyway. A known game that is already running is also picked up when it is not in front yet.
- **Audio diagnostics:** the session log now lists the active audio sources at every pipeline start (`Audio sources: …`), logs which game the app audio follows (or why the front window was not taken as a game), and writes a warning when a saved clip has no audible audio. The clip toast then says "No audio was captured. Check Settings › Audio."
- **Session logs:** each start writes a new file to `%LocalAppData%\Spezi\logs\session-yyyyMMdd-HHmmss.log` instead of one growing `spezi.log`. The first lines record the Spezi version, Windows version and start time. A session still rotates at 4 MB as a safety net. The newest 20 session files are kept, and anything older than 30 days is removed. Existing `spezi.log` / `spezi.old.log` are deleted once on startup. Settings has an Open log link; the error dialog points to the logs folder.

## 1.4.2

- **Automatic replay without a game:** with "Start replay automatically" on, replay starts as soon as Spezi launches (for example with Windows), with or without a game, and keeps running until you turn it off. Game detection is only used for clip names and folders and stops completely while replay is off. Clips saved without a game are named `Desktop_Clip_…`.
- **Favorites:** star clips on gallery tiles (shown on hover, always shown once starred) and on the latest clip. A new "★ Favorites" filter chip. Favorites are stored in `%LocalAppData%\Spezi\favorites.json`; video files are not touched.
- **Automatic cleanup (off by default):** Settings › Background › "Delete clips older than" 30/60/90/180 days. Old clips go to the Recycle Bin at startup and at most once a day. Favorites are always kept; cached thumbnails are removed and every deletion is logged.
- **Volume sliders:** each audio source shows its volume in percent (0–200%), double-click resets to 100%, changes apply live while replay runs and are saved once the slider rests.
- **Gallery:** new clips appear right away while the Gallery is open (save event plus a folder watcher), keeping the current page and filter. "Show in folder" now uses a folder icon.
- **Settings:** the whole header of each settings card toggles it, with hover and keyboard focus highlight. The page keeps scrolling smoothly over combo boxes and the app list (no nested scroll area).
- **Notifications:** the clip-saved toast re-asserts itself on top on every notice, a broken toast window is recreated, and skipped toasts are logged.
- **Stability:**
  - An error in the audio mix no longer terminates the app; it is logged and one audio block is skipped.
  - Repeated identical log messages are collapsed and the log rotates at 4 MB, so a recurring error can no longer grow the log or slow recording.
  - Error dialogs no longer stack up; background task errors are logged.
  - Crash reports are written to `%LocalAppData%\Spezi\logs\crash-*.log` (newest 20 kept).
- **Other:** README rewritten; outdated previews folder removed.

## 1.4.1

- Switching to the Recording tab is instant: the microphone device query runs off the UI thread, recent clip tiles are reused instead of rebuilt, and thumbnails share the Gallery's cache.
- Fixed a missing thumbnail on the Latest clip in the Gallery after deleting a clip.

## 1.4.0

- Settings: switching to the Settings tab is instant. Slow queries (encoders, displays, windows, audio devices) run off the UI thread, and the app list only loads while the Audio card is open.
- New Gallery layout: the latest clip is shown large at the top, game filter chips ("All" plus one per game with counts), a 3-column grid of thumbnails with time, full game name and duration, and pagination with 12 clips per page. Click a tile to play it; right-click for Open, Rename, Open folder and Delete.
- Resource efficiency:
  - Thumbnails are decoded at display size and cached on disk; only the current gallery page is loaded, and images of the previous page are released.
  - Game detection is event-based (foreground window changes) instead of constant 2-second polling while idle.
  - Timers and animations pause while their page is hidden, the window is minimized or Spezi is in the tray. Settings level meters only run while the Audio card is open.
  - Memory is trimmed once when Spezi is hidden to the tray and nothing is recording.
  - One background thread fewer (single-instance signal uses the thread pool).
- Microphone: new Mono switch (on by default). Off keeps the microphone channels as captured (stereo).
- Removed the info icon from Audio & microphone.
- Tooltips are now dark, matching the context menus.
- Settings footer: new "Check for updates" link with inline status (Checking…, You're up to date, Couldn't check), works even when the startup check is off.

## 1.3.2

- Fixed context menus (e.g. the clip ... menu in the Gallery): they are now fully dark with rounded corners, no white bar on the left, accent hover and a red Delete item.

## 1.3.1

- Calmer replay card: while replay is on it simply shows "Last <length> ready to save", without a ticking buffer counter or filling indicator.
- Sharper text on the Save clip and Record buttons and their hotkey badges: the glow no longer blurs the content, and text uses display rendering with pixel snapping.

## 1.3.0

- New Recording page design: the upper half is one big replay power card. Click anywhere on it to turn replay on or off. It shows the state, how much is ready to save, buffer and quality chips, and glows in your accent color while replay is on.
- Save clip and Record sit side by side with hotkey badges. Save clip is disabled with "Turn on replay first" while replay is off; Record turns red with a live timer while recording.
- Recent clips are shown as a grid of up to 8 thumbnails (two rows) with duration badges, plus an empty state.
- Settings: sections are collapsible cards that start collapsed; the "Changes are saved automatically" note is now a subtle line under the title.
- The main window is moved back on screen if it was shown or restored partly off-screen.
- Removed the Test audio button from the audio settings; level meters stay.

## 1.2.0

- Recording page redesign: replay status card with a pulse while active and chips for buffer length and quality; a stronger Save clip button with a clear hotkey badge and an in-button hint when replay is off; a red Start recording button with a live timer; a yellow warning row with a Change hotkeys link when both hotkeys are the same; compact audio chips with a microphone level meter; recent clips as larger tiles with duration badges and an empty state.
- Fixed an error dialog when closing the main window. The notification window is recreated when needed, and notification failures are only logged.
- Updater: when Spezi was not installed with Setup, the updater checks the default install folder and the portable `dist` folder, then lets you pick the folder that contains Spezi.exe instead of aborting.
- Startup update check: once per start and in the background, Spezi checks GitHub Releases. If a newer version exists, a small banner offers Update or Later. Updates are downloaded over HTTPS and run only after the SHA-256 checksum matches. You can turn this off in Settings with Check for updates on startup.
- Lower idle use: hardware encoder detection runs in a short-lived helper process, so GPU driver threads no longer stay in Spezi (settings open: about 45 to 18 threads and about 20 MB less memory). Status timers and level meters pause while the window is minimized.
- Internal: the Notifications settings section uses MVVM (CommunityToolkit.Mvvm) with unit tests; tests no longer write to the user's log.

## 1.1.2

- Settings: the Audio & microphone section is reorganized into two groups, App & system audio and Microphone, each with its own switch. Every source is one compact row with checkbox, name, volume slider and level meter; the long explanation moved into an info tooltip.
- Settings: a new custom color picker in Spezi's style replaces the Windows color dialog: color wheel, hue/saturation/brightness sliders, a validated #RRGGBB field and a before/after preview.
- Settings: the replay slider shows the estimated maximum RAM use; a missing hardware encoder is clearly highlighted.
- Settings: the app version and a GitHub link are shown at the bottom.
- Maximized windows keep Recording, the tabs and the footer centered at a readable width instead of stretching across the screen.
- Fixed the hotkey conflict hint being shown twice.
- Internal: UI threading and error handling hardening, asynchronous gallery scanning, xUnit tests, GitHub Actions CI and tag-based release workflow (installer and updater attached to the GitHub Release), optional code signing, automatic SHA-256 verification, central version in `Directory.Build.props`.

## 1.1.1

- Fixed automatic replay stopping and clearing the buffer after leaving a game. Automatic replay now controls starting only. Once enabled, replay continues through Alt+Tab, desktop use, switching apps and closing a game until it is turned off or Spezi exits. Screen capture includes everything visible on the selected display; an explicitly selected window remains a window source. Replay duration and memory limits still apply.
- Fixed microphone input being audible only on the left or right when an audio interface exposes a single microphone as a stereo device. Microphone channels are mixed to centered mono before encoding. Game, application and system audio retain their stereo channels.
- Fixed resampling-buffer size overflow for larger microphone packets. Existing settings and saved clips are preserved.

For an existing installed or portable copy, finish any recording, exit Spezi from the tray and run `updater/Spezi-Updater.exe`. Select the existing program folder if needed. Use `installer/Spezi-Setup.exe` for a new installation. Keep the complete `dist` folder together when using the portable app.

## 1.1.0

- Videos open in the Windows default player instead of an embedded player.
- Replay length is configured exclusively in Settings, from 15 seconds to 5 minutes in 15-second steps. The redesigned slider has larger minute markers and an accent-colored duration indicator.
- Selected-app audio can capture the current game, Discord, TeamSpeak and other running apps independently of whole-system audio. A microphone remains optional. App audio requires Windows build 20348 or newer.
- The app and installer are in English. All recording and audio options are configured in Settings; first launch opens Recording directly.
- The gallery has larger 16:9 previews, game badges, a compact search field, sorting and card actions. Generated titles are made readable without renaming existing files. Thumbnail loading remains bounded and limited to visible entries.
- A separate offline updater supports installed and portable copies, retains clips and preferences, blocks running-app updates and rejects downgrades.

Finish a recording and exit Spezi from the tray before running the installer or updater. For a new installation, use `installer/Spezi-Setup.exe`. For an existing copy, use `updater/Spezi-Updater.exe` and select its program folder if needed. The portable application is `dist/Spezi.exe`; keep the complete `dist` folder together.

## Detailed update notes

- [ENGLISH_UI_UPDATE](docs/updates/ENGLISH_UI_UPDATE.md)
- [EXTERNAL_PLAYER_UPDATE](docs/updates/EXTERNAL_PLAYER_UPDATE.md)
- [GALLERY_UPDATE](docs/updates/GALLERY_UPDATE.md)
- [HOTKEY_UPDATE](docs/updates/HOTKEY_UPDATE.md)
- [MEDIA_FIX](docs/updates/MEDIA_FIX.md)
- [PERFORMANCE_UPDATE](docs/updates/PERFORMANCE_UPDATE.md)
- [PERSONALIZATION_UPDATE](docs/updates/PERSONALIZATION_UPDATE.md)
- [RECORDING_FIX](docs/updates/RECORDING_FIX.md)
- [REPLAY_APP_AUDIO_UPDATE](docs/updates/REPLAY_APP_AUDIO_UPDATE.md)
- [REPLAY_MICROPHONE_FIX](docs/updates/REPLAY_MICROPHONE_FIX.md)
- [SETTINGS_UPDATE](docs/updates/SETTINGS_UPDATE.md)
- [TOAST_UPDATE](docs/updates/TOAST_UPDATE.md)
