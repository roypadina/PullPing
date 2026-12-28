#requires -Version 5.1
param(
    [string]$InstallDir,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$appName = 'PullPing'
$pathComparison = [StringComparison]::OrdinalIgnoreCase
# -Test works on the registry key and PATH variable of install.ps1 -Test, and starts nothing.
$currentVersion = 'Software\Microsoft\Windows\CurrentVersion'
$linkKey = 'Software\Classes\pullping'
$pathName = 'Path'
if ($Test) {
    $currentVersion = 'Software\PullPing-install-test'
    $linkKey = "$currentVersion\Classes\pullping"
    $pathName = 'PullPingTestPath'
}

# The full path decides, never the name alone: another copy is not ours to touch.
function Get-InstalledAppProcess {
    Get-Process -Name 'PullPingApp' -ErrorAction SilentlyContinue | Where-Object {
        try { $exe = $_.Path } catch { return $false }
        [string]::Equals($exe, $appExe, $pathComparison)
    }
}

# The program of a command line from the registry, or nothing.
function Get-CommandTarget([string]$command) {
    if ($command -match '^\s*(?:"([^"]+)"|(.+?\.exe)(?=\s|$))') {
        $target = $Matches[1]
        if (-not $target) { $target = $Matches[2] }
        [Environment]::ExpandEnvironmentVariables($target)
    }
}

# The pullping:// link and the sign-in entry go only when they start this copy.
function Remove-AppEntries {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("$linkKey\shell\open\command")
    if ($key) {
        try { $command = [string]$key.GetValue('') } finally { $key.Dispose() }
        if ((Get-CommandTarget $command) -ieq $appExe) {
            [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($linkKey, $false)
        }
    }
    $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("$currentVersion\Run", $true)
    if ($run) {
        try {
            foreach ($name in $run.GetValueNames()) {
                if ((Get-CommandTarget ([string]$run.GetValue($name))) -ieq $appExe) { $run.DeleteValue($name, $false) }
            }
        } finally {
            $run.Dispose()
        }
    }
}

# Takes out exactly our entry. The other entries, unexpanded %names% and the value kind stay as they are.
function Remove-UserPath([string]$folder) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
    if (-not $key) { return }
    try {
        $value = [string]$key.GetValue($pathName, '', 'DoNotExpandEnvironmentNames')
        $entries = @($value -split ';')
        if ($entries -notcontains $folder) { return }
        $rest = @($entries | Where-Object { $_ -ine $folder }) -join ';'
        if ($rest) { $key.SetValue($pathName, $rest, $key.GetValueKind($pathName)) }
        else { $key.DeleteValue($pathName) }
    } finally {
        $key.Dispose()
    }
    # Deleting a variable that is not there changes nothing, but sends WM_SETTINGCHANGE to running programs.
    [Environment]::SetEnvironmentVariable('PullPingPathChanged', $null, 'User')
}

function Register-FileCleanup {
    # Keep the script outside the program folder so it survives until sign-in.
    $id = [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $folder = $env:LOCALAPPDATA
    if ($Test) { $folder = [IO.Directory]::GetParent($install).FullName }
    $cleanup = Join-Path $folder "pullping-clean-$id.ps1"
    # PowerShell ends a text at a curly apostrophe too.
    $lines = @(foreach ($file in $pendingFiles) {
        "[IO.File]::Delete('$([Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($file))')"
    })
    $lines += @(foreach ($dir in $pendingDirs) {
        # A later install may already be using this directory.
        $literal = "'$([Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($dir))'"
        "try { [IO.Directory]::Delete($literal) } catch { }"
    })
    $lines += 'Remove-Item -LiteralPath $PSCommandPath -Force'
    [IO.File]::WriteAllLines($cleanup, [string[]]$lines, [Text.UTF8Encoding]::new($true))

    $runOnce = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$currentVersion\RunOnce")
    try {
        $command = 'powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"' -f $cleanup
        $runOnce.SetValue("PullPingCleanup-$id", $command)
    } finally {
        $runOnce.Dispose()
    }
}

$lock = $null
try {
    if (-not $InstallDir) {
        if ($Test) { throw 'Specify a test folder with -InstallDir.' }
        $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\PullPing'
    }
    $install = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    $installPrefix = "$install\"
    if ($installPrefix -eq [IO.Path]::GetPathRoot($installPrefix)) {
        throw 'Specify the PullPing program folder.'
    }
    # Everything in the folder is deleted below.
    $dataPrefix = "$(Join-Path $env:LOCALAPPDATA 'PullPing')\"
    if ($dataPrefix.StartsWith($installPrefix, $pathComparison)) {
        throw 'That folder holds your PullPing data. Choose another one.'
    }
    $appExe = Join-Path $install 'PullPingApp.exe'
    if ([IO.Directory]::Exists([IO.Directory]::GetParent($install).FullName)) {
        $lock = [IO.FileStream]::new("$install.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    }

    $files = @()
    $dirs = @()
    if ([IO.Directory]::Exists($install)) {
        $files = @(Get-ChildItem -LiteralPath $install -Recurse -Force -File)
        $dirs = @(Get-ChildItem -LiteralPath $install -Recurse -Force -Directory |
            Sort-Object FullName -Descending | ForEach-Object FullName) + $install
        if (-not [IO.File]::Exists($appExe) -and ($files | Where-Object Name -NotMatch '\.old-[0-9]+$')) {
            throw 'Specify the PullPing program folder.'
        }
    }

    if (Get-InstalledAppProcess) {
        if (-not $Test) { Start-Process -FilePath $appExe -ArgumentList '--quit' -WorkingDirectory $install }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ((Get-InstalledAppProcess) -and $timer.ElapsedMilliseconds -lt 10000) {
            Start-Sleep -Milliseconds 100
        }
        if (Get-InstalledAppProcess) { throw 'PullPing is still running. Quit it from its tray icon, then run this again.' }
    }

    $shortcut = "$install.lnk"
    if (-not $Test) { $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$appName.lnk" }
    [IO.File]::Delete($shortcut)
    Remove-AppEntries
    Remove-UserPath (Join-Path $install 'claude-marketplace\plugin\bin')
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree("$currentVersion\Uninstall\PullPing", $false)

    $number = [DateTime]::UtcNow.Ticks
    $pendingFiles = [Collections.Generic.List[string]]::new()
    $pendingDirs = [Collections.Generic.List[string]]::new()
    try {
        foreach ($file in $files) {
            try {
                [IO.File]::Delete($file.FullName)
            } catch {
                # In use (the command line of a hook or listener): rename it and delete it at the next sign-in.
                if ($file.Name -match '\.old-[0-9]+$') {
                    $pendingFiles.Add($file.FullName)
                } else {
                    do {
                        $backup = $file.FullName + '.old-' + $number
                        $number++
                    } while (Test-Path -LiteralPath $backup)
                    [IO.File]::Move($file.FullName, $backup)
                    $pendingFiles.Add($backup)
                }
            }
        }
    } finally {
        foreach ($dir in $dirs) {
            try { [IO.Directory]::Delete($dir) } catch { $pendingDirs.Add($dir) }
        }
        if ($pendingFiles.Count -or $pendingDirs.Count) {
            Register-FileCleanup
            Write-Output 'Files in use will be removed at your next sign-in.'
        }
    }

    Write-Output "$appName uninstalled."
    Write-Output "Your data is kept in $(Join-Path $env:LOCALAPPDATA 'PullPing')"
} catch {
    [Console]::Error.WriteLine("Uninstall failed: $($_.Exception.Message)")
    exit 1
} finally {
    if ($lock) { $lock.Dispose() }
}
