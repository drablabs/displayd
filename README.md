# Displayd

A small Windows 11 tray app for people with lots of screens.

- **Browser layout across desktops and monitors (Chrome and Firefox).** Displayd quietly remembers where every browser window is: which virtual desktop, which monitor, what size, and whether it's maximised. When you open the browser the next day and it restores your session, Displayd puts each window back where it was. Chrome and Firefox each get their own saved layout, so you can use either or both.
- **Screen zones.** Split any monitor (e.g. an ultrawide) into side-by-side zones of whatever widths you like, and snap windows into them.
- **Starts with Windows** and **updates itself** from this repo's GitHub releases.

## Install

1. Download `Displayd.exe` from the latest release.
2. Run it. Windows may show "Windows protected your PC" because the app isn't code-signed. Click **More info → Run anyway**.
3. It installs itself to `%LOCALAPPDATA%\Programs\Displayd`, turns on start-with-Windows, and sits in the tray (near the clock; check the `^` overflow).

## Daily use

1. Make the browser reopen your windows:
   - **Chrome:** Settings → On start-up → **Continue where you left off**.
   - **Firefox:** Settings → General → Startup → tick **Open previous windows and tabs**.
2. Arrange your windows across your desktops and monitors once. Displayd saves the layout automatically every time it changes.
3. At the end of the day, quit the whole browser: Chrome **⋮ menu → Exit**, Firefox **☰ menu → Exit**, or **Ctrl+Shift+Q** in either. Don't close the windows one by one with the X, because then the browser only reopens the last one.
4. Next day, open the browser. After a few seconds Displayd moves the windows back to their desktops and monitors.

Tray menu → **Arrange browser windows now** does it on demand.

## Zones

Tray menu → **Screen zones…** (or double-click the tray icon). Pick a monitor, type zone widths like `25, 50, 25`, or use a preset such as *Middle 1920 px*. That one makes the middle zone a normal desktop width, so websites don't need zooming out.

| Keys | Action |
|---|---|
| Ctrl + Alt + 1 / 2 / 3… | Snap the active window into zone 1 / 2 / 3… |
| Ctrl + Alt + ← / → | Move it one zone left/right, continuing onto the next monitor |
| Hold Shift while dragging | Show the zones; release over one to snap |

## Troubleshooting

Tray menu → **Diagnostics…** shows the Windows build, whether virtual desktops are working, the monitors, and the saved layout. It can copy that text to the clipboard. Logs are in `%APPDATA%\Displayd\displayd.log`.

Moving windows between virtual desktops uses undocumented Windows interfaces (the same ones as [VirtualDesktopAccessor](https://github.com/Ciantic/VirtualDesktopAccessor)). They work on Windows 11 24H2/25H2 but can break after a major Windows update. If that happens, everything else keeps working and a Displayd update fixes it.

## Releasing an update

1. Change the code, bump the number in `VERSION` (e.g. `0.2.0`), and update `RELEASE_NOTES.md`.
2. Push to `main`.
3. GitHub Actions builds `Displayd.exe` and, because the version is new, publishes release `v0.2.0` with it attached. Every installed copy offers the update within about 6 hours, or right away from the tray menu → **Check for updates**.
