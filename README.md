<p align="center"><img src="docs/icon.png" width="112" alt="Paste to Folder icon"></p>
<h1 align="center">Paste to Folder</h1>
<p align="center">Take a screenshot, click into a folder, press <b>Ctrl+V</b>. It's saved there as a PNG.</p>
<p align="center">
  <a href="https://github.com/ecdesigns2007/paste-to-folder/releases/latest"><img src="https://img.shields.io/github/v/release/ecdesigns2007/paste-to-folder?label=download&color=f59e0b" alt="Download the latest release"></a>
  <a href="https://github.com/ecdesigns2007/paste-to-folder/actions/workflows/build.yml"><img src="https://github.com/ecdesigns2007/paste-to-folder/actions/workflows/build.yml/badge.svg" alt="Build status"></a>
</p>

Windows File Explorer won't paste a copied image as a file. This tiny tray app makes it work. It's one small download, it doesn't need admin rights, and it uninstalls like any other app.

| Press Ctrl+V in a folder | Press Enter, done |
|---|---|
| ![Save dialog open over a folder](docs/paste.png) | ![The new PNG in the folder](docs/saved.png) |

## Download

1. Get **[PasteToFolder.exe](https://github.com/ecdesigns2007/paste-to-folder/releases/latest/download/PasteToFolder.exe)** from the latest release.
2. Open it and click **Install**. A folder icon appears in the system tray.
3. That's it. You can delete the download.

<img src="docs/install.png" width="420" alt="Install window with options to start with Windows and add a right-click entry">

**To update,** download the newer exe, open it and click **Update**. Your settings are kept.

**Windows may say "Windows protected your PC".** The exe isn't code-signed, so SmartScreen doesn't recognize it. If you're happy to run it, choose **More info**, then **Run anyway**. You can also check the file against the SHA-256 on the release page, or [build it yourself](#build-it-yourself).

Made for and tested on Windows 11. Windows 10 should work but hasn't been tested.

## Use it

1. Copy an image: snip something with **Win+Shift+S**, or use Copy image in a browser.
2. Click into any File Explorer folder, or the desktop.
3. Press **Ctrl+V**, type a name if you want one, and press **Enter**.

You can also right-click empty space in a folder and pick **Paste image here**. On Windows 11 that's under **Show more options**, or use Shift+right-click.

Every other Ctrl+V is left alone, including copied files, the address bar, the search box and renaming. It only steps in when the file list has focus and the clipboard holds an image.

The dialog follows your light or dark mode and your accent color:

| Light | Dark |
|---|---|
| ![Dialog in light mode](docs/dialog-light.png) | ![Dialog in dark mode](docs/dialog-dark.png) |

## Settings

Right-click the tray icon:

<img src="docs/tray-menu.png" width="420" alt="Tray menu">

- **Ask for a file name**: turn this off to save instantly as `Screenshot 2026-12-26 at 4.33.24 PM.png`.
- **Show "Paste image here" on right-click**
- **Start with Windows**

You choose the last two when you install, and can change them here any time.

## Privacy

To notice Ctrl+V, the app uses a Windows keyboard hook. It only checks for that one shortcut and doesn't record what you type. It never connects to the internet.

It keeps its settings and a small log in `%APPDATA%\PasteToFolder`. The log lists the files it saved and any problems.

## Uninstall

Go to **Settings > Apps > Installed apps**, find **Paste to Folder**, and choose **Uninstall**. That removes the app, its settings, and its startup and right-click entries. Images you've saved stay where they are.

If you used version 1.2 or older, installing the new version takes over from it. You can then delete the old exe.

## Troubleshooting

- **Nothing happens on Ctrl+V:** click empty space in the file list first, then try again. The log says why a paste was skipped.
- **"This location isn't a regular folder":** Home, This PC and Libraries aren't real folders, so there's nowhere to save.
- **You get two copies:** Snipping Tool also saves every snip to `Pictures\Screenshots`. Turn that off in its settings under **Automatically save original screenshots**.
- **Something else:** [open an issue](https://github.com/ecdesigns2007/paste-to-folder/issues).

## Build it yourself

Clone the repo and run `build.cmd`. It uses the C# compiler that comes with Windows, so there's nothing to install. The result is `bin\PasteToFolder.exe`, which is both the app and its installer. It installs to `%LOCALAPPDATA%\Programs\PasteToFolder`. For scripts, use `--install --quiet` and `--uninstall --quiet`.

All the code is in [`src/PasteToFolder.cs`](src/PasteToFolder.cs), including the icon, which is drawn in code. That compiler only supports C# 5.

Release downloads are built from this source by [GitHub Actions](.github/workflows/build.yml). To confirm a download came from there:

```
gh attestation verify PasteToFolder.exe --repo ecdesigns2007/paste-to-folder
```

## Code signing policy

Releases aren't code-signed yet.

- **Committer, reviewer and approver:** [ecdesigns2007](https://github.com/ecdesigns2007)
- **Builds:** every release is built from this repository by GitHub Actions
- **Privacy:** this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it

## License

[MIT](LICENSE). Free and open source: use it, change it and share it however you like.
