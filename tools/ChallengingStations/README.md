# Challenging stations

A local radio server whose stations misbehave on purpose. It exercises Traydio's playback
retries, engine switching, watchdog recovery and radio static with the real engines
(MediaPlayer and LibVLC), which unit tests can't load. It was written for issue #174.

## Run it

```powershell
pwsh -NoProfile -File tools\ChallengingStations\Start-ChallengingStations.ps1
```

- It needs ffmpeg once, to generate the test tone into `media\`.
- It compiles `ChallengingStationServer.cs` in-process with `Add-Type`, so there is no build or
  restore. Use a fresh PowerShell each run, because an Add-Type type can't be reloaded.
- It listens on `http://127.0.0.1:8517` (loopback only). Use `-Port` to change that.
- It writes `stations.m3u` next to the script. Import it with **Import stations** on the
  Playing page or in Settings.
- It logs every connection (id, method, path, open and close times, bytes, concurrent count)
  to the console and to `logs\`.
- Open `http://127.0.0.1:8517/` in a browser for the scenario list.

The audio is a soft whole-tone scale, one note per second, on an 8-second loop. Gaps, repeats
and skips are easy to hear. It is deliberately a tone and not noise, so it can't be confused
with the app's radio static.

## Scenarios

| Path | Simulates | Expected after the fix |
|---|---|---|
| `/ok`, `/ok-aac` | Healthy station (MP3 128k; AAC ADTS, like issue #174's station) | Plays within a second or so. Pause and play resume cleanly. |
| `/slow-reconnect` | First connection is immediate. Any audio connection within 30s of the last one waits 5.5s for headers, and so does the native engine's HEAD probe. This is the pause-then-play repro from the issue. | Pause, then play within 30s. **Auto:** "Buffering" for about 6s, then it plays on LibVLC. **Native preferred:** about 11s, because the probe gives up at 5s and the GET then waits 5.5s, still inside the 15s open wait. Either way it stays on the same engine, and there is no `watchdog SoftRetry` during the wait. |
| `/slow-start` | Every connection waits 7s for headers | **Auto:** LibVLC plays after about 8s with no engine switch. At the default buffer setting the deadline is now LibVLC's 3s cache + 6s = 9s, so the margin is tight; a higher buffer setting lengthens the deadline. **Native preferred:** the HEAD probe gives up at 5s, then the GET waits 7s, well inside the 15s native open wait. It plays on native after about 12s with no switch. |
| `/too-many-clients` | 403 "Too many clients connected" beyond 2 connections. A closed connection keeps its slot for 8s. | Pause, then play within 8s: one error message, static stops, no retry loop. Play again after 8s and it works. |
| `/one-client` | The same, with 1 slot, so the metadata poller and the player compete | Shows what the ICY poller costs on a capped station. Use the server log to count connections. |
| `/stall-after-20` | 20s of audio, then the socket stays open with nothing on it. No error and no close: only the engine's buffer running dry or the silence monitor can notice. | Once the engine's buffer drains, either the engine reports buffering or the silence monitor fires (default timeout 5s). Then the watchdog runs one recovery, and each reconnect plays another 20s. |
| `/drop-after-20` | 20s of audio, then a connection reset | LibVLC reconnects by itself (`:http-reconnect`), or the watchdog recovers. Never more than one recovery at a time. |
| `/flaky` | Every second audio connection gets a 503 | Recovery gets through on a retry without bouncing between engines. |
| `/dead` | Every connection, HEAD included, gets a 503 | One error message within a few seconds, static stops and stays stopped, and nothing reconnects afterwards. |
| `/hang` | The connection is accepted and never answered | A timeout on the first engine, at most one switch, a timeout on the second, then one error. Static stops and nothing reconnects afterwards. It takes a while, roughly 20–30s, because each engine gets its full deadline. |

Add `?fmt=mp3` or `?fmt=aac` to change the format. Add any other query, such as `?run=2`, to
get a URL with no engine memory: Traydio remembers the working engine per exact URL. Or use
**Reset engine memory** in Settings between runs.

## What to look for in the app log

These lines come from the attempt-ownership change. Each one marks a decision:

- `Attempt #N started (user play)` / `(watchdog SoftRetry)` / `(engine fallback)` / `(cast target change)`
- `attempt superseded: '...' was still in flight and stands down`, followed by `Attempt #N ... superseded; standing down`
- `Watchdog skipped: attempt in flight`, and `Watchdog skipped recovery (...): after the delay, ...`
- `Handing the LibVlc failure to attempt #N`
- `Stale event ignored: ...`. These are events from the engine that is no longer active, or that arrived after a failure.
- `Entered failed state (...)`, then `Playback failed and was reported; recovery and silence monitoring off until the next play`
- `Attempt #N confirmed playback`

Things that should no longer happen:

- Two attempts preparing at once.
- A `Recovery attempt` while `Attempt #N` has not confirmed or settled.
- `did not reach playback` a fraction of a second before `LibVLC state -> isPlaying=True`.
- `Raising BufferingStateChanged(True)` after `Entered failed state`.

Server side, an orphaned connection shows up as an audio connection that stays open while the
app is paused or playing a different scenario.

## Suggested pass

1. Run each scenario with **Playback engine** set to Auto (LibVLC first), then to Native
   preferred.
2. On `/slow-reconnect` and `/too-many-clients`, pause and play quickly a few times. Also switch
   to another station while it is still buffering.
3. To see the old behaviour for comparison, build the last commit in a separate worktree, so
   the fix and this harness stay where they are:

   ```powershell
   git worktree add ..\Trdo-baseline HEAD
   # build and run ..\Trdo-baseline, then play /slow-reconnect and pause/play it
   git worktree remove ..\Trdo-baseline
   ```

   Don't use `git stash`: it leaves the new untracked source files behind, and the old code
   won't compile with them. If the old build doesn't misbehave on `/slow-reconnect`, the scenario
   isn't testing what it should.
