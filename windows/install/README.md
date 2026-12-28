# PullPing for Windows: install

For Windows x64, per user, without administrator rights.

## Install or update

Unpack `pullping-windows-x64.tgz` and run the script in the `PullPing` folder:

```powershell
tar -xzf pullping-windows-x64.tgz
powershell -ExecutionPolicy Bypass -File .\PullPing\install.ps1
```

`-NoStart` does not start the app afterwards, `-InstallDir <folder>` chooses another program folder (not `%LOCALAPPDATA%\PullPing`, that one holds your data).

An update is the same command with the new package. It asks a running PullPing to quit and waits up to 10 seconds; when the app stays, the script says so and changes nothing. It never ends a program by force. `pullping.exe` processes of open agent sessions keep running: their file is renamed aside and deleted at a later install.

## Uninstall

**Settings > Apps > Installed apps > PullPing > Uninstall**, or:

```powershell
powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\PullPing\uninstall.ps1"
```

Program files still in use are removed at your next sign-in. Your data stays in `%LOCALAPPDATA%\PullPing`; delete that folder yourself to remove it. A Claude Code plugin you installed from PullPing is not removed: `claude plugin uninstall pullping@pullping`, then `claude plugin marketplace remove pullping`.

## What it changes

- Program files in `%LOCALAPPDATA%\Programs\PullPing`.
- A Start menu entry.
- An entry under Installed apps (`HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\PullPing`).
- Your user PATH: one added folder, `...\PullPing\claude-marketplace\plugin\bin`, for the `pullping` command. Open a new terminal to use it.

Uninstall undoes these and also removes the `pullping://` link and the sign-in start entry when they start this copy.

## Build and test

On macOS or Linux with the .NET 10 SDK: `windows/Scripts/build.sh [version]` writes `windows/out/PullPing/` and `windows/out/pullping-windows-x64.tgz`.

`-Test` tries the scripts without touching the real installation: it needs `-InstallDir`, uses the registry key `HKCU\Software\PullPing-install-test` and the variable `PullPingTestPath` in place of `Path`, writes the shortcut next to the folder, and starts nothing.
