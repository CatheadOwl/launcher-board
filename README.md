# launcher-board

launcher-board turns a folder of launcher scripts into a visual control panel: **group** your scripts into workflows, **start** them with one click from a tray app on Windows and macOS, and **watch** live status lights that tell you whether each service is actually up (port listening / process alive / command line running).

![The launcher-board panel: entries grouped by workflow, each with a status light](screenshot.png)

简体中文说明见 [README.zh-CN.md](README.zh-CN.md)。

## How it works

- **One manifest, your home.** Entries live in `%USERPROFILE%\.launcher-board\launchers.toml` (Windows) or `~/.launcher-board/launchers.toml` (macOS) — one file per machine, never in the repo. To start, copy [`launchers.sample.toml`](launchers.sample.toml) there and edit it (the app points you at this path when it finds no manifest).
- **Groups = workflows.** Each `[[groups]]` renders as a tray submenu and a panel section; entries start with one click.
- **Status LEDs.** Declare a probe per entry and the panel keeps a light on it, polled every few seconds: `●` running, `○` stopped, `◌` no probe configured.
- **Close-to-stop.** Entries run in their own windows — a console window on Windows, a Terminal window on macOS; closing the window stops the entry. The panel itself shrinks back to the tray on close — real exit lives in the tray menu.

## Install

**Portable downloads** — grab an artifact from GitHub Releases, unpack it anywhere and run it. It lives in the tray (on macOS, in the menu bar):

| Artifact | Use |
|---|---|
| `launcher-board-<version>-win-x64.zip` | Self-contained — no .NET install needed; first launch, see [Windows](#windows) |
| `launcher-board-<version>-win-x64-framework-dependent.zip` | Smaller download — needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0); first launch, see [Windows](#windows) |
| `launcher-board-<version>-osx-arm64.tar.gz` | macOS on Apple Silicon — self-contained `launcher-board.app`, see [macOS](#macos) |

Windows 10/11 x64; macOS 14 or later on Apple Silicon. To build from source you need the .NET 11 SDK — `global.json` holds the minimum version (the app itself targets the .NET 10 runtime):

```sh
dotnet run build/release.cs   # produces the release artifacts (exactly as shipped) under dist/
```

The packaging recipe lives only in `build/release.cs` — the self-contained and framework-dependent single-file exe forms and the macOS app bundle come out of the same pipeline that ships the artifacts; run it from the clone root. The artifacts on Releases are built by [the release workflow](https://github.com/CatheadOwl/launcher-board/blob/main/.github/workflows/release.yml) running this same script on the tagged commit. An artifact's name carries the version from `src/LauncherBoard/LauncherBoard.csproj`, and a release tag is `v` plus that version.

### Windows

The executables are not signed. Microsoft Defender SmartScreen checks a downloaded program's reputation before letting it start, and an unsigned one begins every release from zero, so expect a freshly downloaded copy to be stopped with **Windows protected your PC**. That means Windows has no reputation for the program yet, not that the download is damaged.

To start it anyway — for a copy you took from this repository's Releases — choose **More info**, then **Run anyway**. Windows remembers that for the copy: it drops the download mark from the file, and later starts go straight through. By [Microsoft's account](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation) the prompt stops once a release has enough download history (it can take weeks and hundreds of clean installs), and every new release starts over. Enterprise policy may forbid continuing, and on Windows 11 a PC with Smart App Control on blocks an unsigned program that has no reputation yet.

A program that starts the board on your behalf — seen with PowerShell's `Start-Process` — meets an older box instead, **Open File - Security Warning** (Publisher: Unknown Publisher; **Run** / **Cancel**), which asks again on every start until the file is unblocked.

### macOS

The app ships as `launcher-board.app` inside a tarball. It is not notarized and carries no Developer ID signature — its executables carry at most the ad-hoc signature the build gave them — so the install steps end with signing it on your Mac. Once you have downloaded it:

1. Unpack it. A tar keeps the execute bits that a zip written on Windows would drop:

   ```sh
   tar xzf launcher-board-<version>-osx-arm64.tar.gz
   ```

2. Move `launcher-board.app` where it will stay (`/Applications` is fine). Start-at-login records the path the app runs from, so put it there before you turn that on.
3. Clear the download mark. macOS answers a marked copy with “launcher-board is damaged and can't be opened” and offers no way to approve it, so this step is not optional:

   ```sh
   xattr -dr com.apple.quarantine launcher-board.app
   ```

4. Sign it on your Mac. The signature is ad-hoc — it only tells macOS the bundle is intact — and the kernel refuses to run an unsigned app on Apple Silicon:

   ```sh
   codesign --force --deep --sign - launcher-board.app
   ```

5. Open it (`open launcher-board.app`, or double-click it in Finder).

What to expect on macOS:

- **No Dock icon, no window on start.** The app lives in the menu bar. Click the icon and choose **Open panel** — it is the first item. Launching the app again while it runs does not start a second copy; go through the menu-bar icon instead. Exit is the last item of that menu.
- **Entries run in Terminal windows.** Closing a window stops the entry (Terminal asks you to confirm while the entry is still running).
- **Scripts you can point at:** `.sh`, `.command`, `.py`, `.js`, `.mjs`, `.cjs`, or a `run` + `args` command line. Windows-only types (`.bat`, `.cmd`, `.lnk`, `.exe`, `.ps1`) are refused as such. Entries start through a login shell, so they see the `PATH` built in `~/.zprofile`; tools initialised only in `~/.zshrc` (nvm, pyenv) are not found. A one-line command given to `new` or `edit --args` still splits on the Windows rules: quote with double quotes, single quotes are literal.
- **Not available on macOS:** embedded terminals, startup hosting and system notifications. Their controls stay visible but disabled, with the reason spelled out.
- **Icons draw as placeholder boxes** for now; text is unaffected.
- **Start the app with the display on.** A start while the display is asleep crashes; start it again.
- **The CLI is the executable inside the bundle:** `/Applications/launcher-board.app/Contents/MacOS/launcher-board`. Alias it if you use it a lot.

## Writing entries

An entry either points at a file (the launch method is picked by extension: `.bat`/`.cmd`/`.lnk`/`.exe`/`.py`/`.ps1`/`.mjs`/`.js`, or `.sh`/`.command`/`.py`/`.js`/`.mjs`/`.cjs` on macOS) or spells out a command line (`run` + `args`). Paths use TOML single-quoted literals so backslashes need no escaping:

```toml
[[groups]]
name = "web"

  [[groups.items]]
  name = "dashboard"
  desc = "Local web dashboard on port 8080."
  file = 'C:/Users/me/Desktop/launchers/start-dashboard.cmd'
  status = { port = 8080 }          # LED: is something listening on 8080?

  [[groups.items]]
  name = "cli helper"
  run = "npx"
  args = ['example-cli-helper']     # explicit command line (escape hatch)
```

Per-entry extras: `cwd` (defaults to the script's folder, same as double-clicking), `env` (incremental environment variables), `title` (new window title), `enabled = false` (hide but keep). Probes are one-per-entry inline tables: `{ port = 8080 }`, `{ process = "app.exe" }` (`process = "node"` on macOS, where process names carry no `.exe`), or `{ name = "node.exe", cmdline = "gateway.mjs" }` when several processes share an executable name.

Save the manifest and changes apply within seconds — the file is hot-reloaded, no restart. An old `launchers.yaml` migrates to TOML automatically on first start (the original is kept as `.bak`; comments need to be moved over by hand).

If you prefer a portable setup, drop a `launchers.toml` next to the exe and it will be used instead of the home one.

## Embedded terminals and startup hosting

Two opt-in behaviors on top of plain launch-and-watch, Windows only — on macOS both are unavailable and their controls stay disabled with the reason:

- **Embedded terminal** — a card can host its own terminal inside the panel (ConPTY), so a long-running job's output stays visible without a floating window. Toggle per card in the panel; the manifest can declare the default.
- **Startup hosting** — declare a hosted entry and the board starts it when the board launches, restarts it if it dies (with a rate limit so a crash loop can't spin), and hard-kills the whole child tree when the board exits:

  ```toml
  hosting = { mode = "session" }
  # optional: after = ["other-entry"]  delay = 5  restart = { window = 60, max = 3 }
  ```

## CLI (for scripts and agents)

The same core is exposed headlessly with stable English output and conventional exit codes (0 success, 1 refusal, 2 usage):

```
launcher-board register <file> --group <g> [--name n] [--desc d] [--in-place]
launcher-board new "<command line>" --group <g> [--name n] [--desc d]
launcher-board list
launcher-board edit <group/name> [--name n] [--desc d] [--group g] [--run ... --args ... --env K=V ...]
launcher-board delete <group/name> [--purge-script]
launcher-board hosting start|stop|restart <group/name>
```

Ids are `group/name` as printed by `list`. The hosting verbs talk to a running board instance — with no board running they refuse with exit 1 rather than spawning anything themselves (hosted processes are owned by the board, so a one-shot process cannot hold them). Writes go through the same comment-preserving engine as the UI and land atomically; a running panel picks them up hot. Root flags `--help` / `-h` / `--version` work headlessly too (`--version` prints the version and the commit it was built from).

Typical agent loop: `launcher-board new "python serve.py --port 8080" --group web --desc "dev server"` → `launcher-board list` → done; the tray picks it up hot. Entries can be isolated per profile with `--profile <p>` (settings, scripts library, manifest and hosting pipe all follow the profile home).

## Self-test

The binary carries a built-in self-test suite: `launcher-board --verify` runs synthetic checks without launching anything, and `launcher-board --live <group/name>` really starts one entry and watches its probe flip. Both are aimed at development checkouts — on an installed copy without the repository test fixtures, `--verify` reports two fixture failures and stops cleanly by design.

## Issues and pull requests

Bug reports and feature requests are welcome as [issues](https://github.com/CatheadOwl/launcher-board/issues). This repository is a release projection of a private source tree — each release replaces `main` with a single fresh commit — so a pull request cannot be merged; describe the change in an issue instead.

## License

[MIT](LICENSE). The distributed packages list the licenses of the components they bundle in `THIRD-PARTY-NOTICES.txt`.
