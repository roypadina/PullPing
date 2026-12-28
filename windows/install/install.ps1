#requires -Version 5.1
param(
    [string]$InstallDir,
    [switch]$NoStart,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$appName = 'PullPing'
$appFile = 'PullPingApp.exe'
$cliFile = 'claude-marketplace\plugin\bin\pullping.exe'
$pathComparison = [StringComparison]::OrdinalIgnoreCase
# -Test writes to a registry key and a PATH variable of its own, and starts nothing.
$currentVersion = 'Software\Microsoft\Windows\CurrentVersion'
$pathName = 'Path'
if ($Test) {
    $currentVersion = 'Software\PullPing-install-test'
    $pathName = 'PullPingTestPath'
}
$uninstallKey = "$currentVersion\Uninstall\PullPing"

# The full path decides, never the name alone: another copy is not ours to touch.
function Get-InstalledAppProcess {
    Get-Process -Name 'PullPingApp' -ErrorAction SilentlyContinue | Where-Object {
        try { $exe = $_.Path } catch { return $false }
        [string]::Equals($exe, $appExe, $pathComparison)
    }
}

function Stop-InstalledApp {
    if (-not (Get-InstalledAppProcess)) { return }
    if (-not $Test) {
        Start-Process -FilePath $appExe -ArgumentList '--quit' -WorkingDirectory $install
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-InstalledAppProcess) -and $timer.ElapsedMilliseconds -lt 10000) {
        Start-Sleep -Milliseconds 100
    }
    if (Get-InstalledAppProcess) { throw 'PullPing is still running. Quit it from its tray icon, then run this again.' }
}

# A running program can be renamed, but not overwritten.
function Move-ProgramFileAside([string]$path) {
    $number = [DateTime]::UtcNow.Ticks
    do {
        $backup = "$path.old-$number"
        $number++
    } while (Test-Path -LiteralPath $backup)
    [IO.File]::Move($path, $backup)
    $backup
}

# Adds the folder once. The other entries, unexpanded %names% and the value kind stay as they are.
function Add-UserPath([string]$folder) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        $value = [string]$key.GetValue($pathName, '', 'DoNotExpandEnvironmentNames')
        if (($value -split ';') -contains $folder) { return }
        $kind = [Microsoft.Win32.RegistryValueKind]::ExpandString
        if ($key.GetValueNames() -contains $pathName) { $kind = $key.GetValueKind($pathName) }
        if (-not $value) { $value = $folder }
        elseif ($value.EndsWith(';')) { $value = "$value$folder;" }
        else { $value = "$value;$folder" }
        $key.SetValue($pathName, $value, $kind)
    } finally {
        $key.Dispose()
    }
    # Deleting a variable that is not there changes nothing, but sends WM_SETTINGCHANGE to running programs.
    [Environment]::SetEnvironmentVariable('PullPingPathChanged', $null, 'User')
}

$lock = $null
$stage = $null
$oldFiles = @{}
$newFiles = [Collections.Generic.List[string]]::new()
$newDirs = [Collections.Generic.List[string]]::new()
$registry = $null
$registryTouched = $false
$shortcutTouched = $false
$savedValues = @{}
$rollbackErrors = [Collections.Generic.List[string]]::new()

try {
    if (-not $InstallDir) {
        if ($Test) { throw 'Specify a test folder with -InstallDir.' }
        $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\PullPing'
    }
    $install = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    $source = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
    $installPrefix = "$install\"
    $sourcePrefix = "$source\"
    if ($installPrefix.StartsWith($sourcePrefix, $pathComparison) -or
        $sourcePrefix.StartsWith($installPrefix, $pathComparison) -or
        $installPrefix -eq [IO.Path]::GetPathRoot($installPrefix)) {
        throw 'Use an install folder outside the unpacked package.'
    }
    # An update deletes every file that is not its own, and the app cleans up in there.
    $dataPrefix = "$(Join-Path $env:LOCALAPPDATA 'PullPing')\"
    if ($installPrefix.StartsWith($dataPrefix, $pathComparison) -or $dataPrefix.StartsWith($installPrefix, $pathComparison)) {
        throw 'That folder holds your PullPing data. Choose another one.'
    }
    if ($install.Contains(';')) { throw 'The install folder cannot have a ; in its name: it goes into PATH.' }

    foreach ($required in @($appFile, $cliFile, 'uninstall.ps1')) {
        if (-not [IO.File]::Exists((Join-Path $source $required))) {
            throw "Package file missing: $required."
        }
    }
    $appExe = Join-Path $install $appFile
    $parent = [IO.Directory]::GetParent($install).FullName
    [void][IO.Directory]::CreateDirectory($parent)
    $lock = [IO.FileStream]::new("$install.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)

    $existing = @()
    if ([IO.Directory]::Exists($install)) {
        $existing = @(Get-ChildItem -LiteralPath $install -Recurse -Force -File)
    }
    if (-not [IO.File]::Exists($appExe) -and
        ($existing | Where-Object Name -NotMatch '\.old-[0-9]+$')) {
        throw 'Choose an empty folder or an existing PullPing installation.'
    }

    # Prepare the new files on the install drive before touching the old version.
    $stage = Join-Path $parent ('.pullping-install-' + [guid]::NewGuid().ToString('N'))
    $payload = [IO.Directory]::CreateDirectory((Join-Path $stage 'payload')).FullName
    $payloadPrefix = "$payload\"
    foreach ($item in Get-ChildItem -LiteralPath $source -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $payload -Recurse -Force
    }
    $stagedFiles = @(Get-ChildItem -LiteralPath $payload -Recurse -File -Force)
    $stagedDirs = @(Get-ChildItem -LiteralPath $payload -Recurse -Directory -Force | Sort-Object FullName)

    # A test keeps its shortcut next to the test folder, not in the Start menu.
    $shortcut = "$install.lnk"
    if (-not $Test) { $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$appName.lnk" }
    $newShortcut = Join-Path $stage "$appName.lnk"
    $oldShortcut = Join-Path $stage 'previous.lnk'
    if ([IO.File]::Exists($shortcut)) { [IO.File]::Copy($shortcut, $oldShortcut) }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($newShortcut)
    $link.TargetPath = $appExe
    $link.WorkingDirectory = $install
    $link.Save()

    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $uninstall = '"{0}" -NoProfile -ExecutionPolicy Bypass -File "{1}" -InstallDir "{2}"' -f
        $powershell, (Join-Path $install 'uninstall.ps1'), $install
    if ($Test) { $uninstall += ' -Test' }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload $appFile)).ProductVersion
    $values = @{
        DisplayName = $appName
        DisplayVersion = [string]($version -replace '\+.*$', '')
        DisplayIcon = '"' + $appExe + '",0'
        InstallLocation = $install
        UninstallString = $uninstall
        NoModify = 1
        NoRepair = 1
    }
    $registry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($uninstallKey, $true)
    $hadRegistry = $null -ne $registry
    if ($hadRegistry) {
        foreach ($name in $registry.GetValueNames()) {
            if ($values.ContainsKey($name)) {
                $savedValues[$name] = @{
                    Value = $registry.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
                    Kind = $registry.GetValueKind($name)
                }
            }
        }
    }

    Stop-InstalledApp

    if (-not [IO.Directory]::Exists($install)) {
        [void][IO.Directory]::CreateDirectory($install)
        $newDirs.Add($install)
    }
    foreach ($dir in $stagedDirs) {
        $destination = Join-Path $install $dir.FullName.Substring($payloadPrefix.Length)
        if (-not [IO.Directory]::Exists($destination)) {
            if ([IO.File]::Exists($destination)) {
                $oldFiles[$destination] = Move-ProgramFileAside $destination
            }
            [void][IO.Directory]::CreateDirectory($destination)
            $newDirs.Add($destination)
        }
    }
    foreach ($file in $stagedFiles) {
        $destination = Join-Path $install $file.FullName.Substring($payloadPrefix.Length)
        if ([IO.File]::Exists($destination)) {
            $oldFiles[$destination] = Move-ProgramFileAside $destination
        }
        [IO.File]::Move($file.FullName, $destination)
        $newFiles.Add($destination)
    }
    foreach ($file in $existing) {
        if ($file.Name -notmatch '\.old-[0-9]+$' -and -not $oldFiles.ContainsKey($file.FullName)) {
            $oldFiles[$file.FullName] = Move-ProgramFileAside $file.FullName
        }
    }

    $shortcutTouched = $true
    [IO.File]::Copy($newShortcut, $shortcut, $true)

    if (-not $hadRegistry) {
        $registry = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($uninstallKey)
    }
    $registryTouched = $true
    foreach ($name in $values.Keys) { $registry.SetValue($name, $values[$name]) }

    # Last, so that a failure before this leaves PATH alone.
    Add-UserPath (Split-Path (Join-Path $install $cliFile))

    # A later install retries the files that Windows still has open.
    foreach ($file in Get-ChildItem -LiteralPath $install -Recurse -Force -File -ErrorAction SilentlyContinue) {
        if ($file.Name -match '\.old-[0-9]+$') {
            try { [IO.File]::Delete($file.FullName) } catch { }
        }
    }
} catch {
    $failure = $_.Exception.Message
    if ($registryTouched) {
        try {
            if ($hadRegistry) {
                foreach ($name in $values.Keys) {
                    if ($savedValues.ContainsKey($name)) {
                        $saved = $savedValues[$name]
                        $registry.SetValue($name, $saved.Value, $saved.Kind)
                    } else {
                        $registry.DeleteValue($name, $false)
                    }
                }
            } else {
                $registry.Dispose()
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($uninstallKey, $false)
            }
        } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($shortcutTouched) {
        try {
            if ([IO.File]::Exists($oldShortcut)) {
                [IO.File]::Copy($oldShortcut, $shortcut, $true)
            } elseif ([IO.File]::Exists($shortcut)) {
                [IO.File]::Delete($shortcut)
            }
        } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    foreach ($file in $newFiles) {
        try {
            [IO.File]::Delete($file)
        } catch {
            try { $null = Move-ProgramFileAside $file } catch { $rollbackErrors.Add($_.Exception.Message) }
        }
    }
    for ($i = $newDirs.Count - 1; $i -ge 0; $i--) {
        try { [IO.Directory]::Delete($newDirs[$i]) } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    foreach ($path in $oldFiles.Keys) {
        try { [IO.File]::Move($oldFiles[$path], $path) } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    [Console]::Error.WriteLine("Install failed: $failure")
    if ($rollbackErrors.Count) {
        [Console]::Error.WriteLine('Restore failed: ' + ($rollbackErrors -join '; '))
    }
    exit 1
} finally {
    if ($registry) { $registry.Dispose() }
    # After a failed restore the stage stays: it holds the previous shortcut.
    if ($stage -and -not $rollbackErrors.Count) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($lock) { $lock.Dispose() }
}

Write-Output "$appName installed in $install."
if (-not $Test -and -not $NoStart) { Start-Process -FilePath $appExe -WorkingDirectory $install }
