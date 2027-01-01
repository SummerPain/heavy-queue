# Builds the queue and the Load panel from program\ with the compiler that ships with Windows and puts them into %USERPROFILE%\tools\heavy.
# Run it again to update: it works while jobs run, and games.txt, locks.txt, LOCAL.md and state\ stay as they are.
#   powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
#     -Check              only say whether this version is installed
#     -ShortcutIn DIR     also make a shortcut to the panel in that folder, "Desktop" for the desktop; one that is there is kept
#     -To DIR             for checks of a changed program: put everything there instead (test_heavy.py DIR)
param([switch]$Check, [string]$ShortcutIn, [string]$To = (Join-Path $env:USERPROFILE 'tools\heavy'))
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT' -or [Environment]::OSVersion.Version.Major -lt 10 -or -not [Environment]::Is64BitOperatingSystem) {
    Write-Output 'Not installed: the queue is made of Windows parts (job objects, desktops) and needs 64-bit Windows 10 or 11.'; exit 1
}
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$net\csc.exe") -or -not (Test-Path "$net\WPF\PresentationFramework.dll")) {
    Write-Output "Not installed: the .NET Framework 4 with its compiler and WPF is missing in $net. It is a part of Windows 10 and 11."; exit 1
}

$from = Join-Path $PSScriptRoot 'program'
$queue = 'Heavy.cs', 'Level.cs', 'Presence.cs', 'Outside.cs', 'History.cs', 'Pulse.cs'
$panel = 'Panel.cs', 'Graph.cs'

# The version is a fingerprint of what gets installed, line ends left out: git may change those.
$all = New-Object IO.MemoryStream
foreach ($f in $queue + $panel + 'Panel.xaml', 'load.ico', 'heavy.ps1', 'README.md') {
    foreach ($b in [IO.File]::ReadAllBytes("$from\$f")) { if ($b -ne 13) { $all.WriteByte($b) } }
}
$version = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($all.ToArray())).Replace('-', '').Substring(0, 12).ToLower()
$there = if (Test-Path "$To\version.txt") { (Get-Content "$To\version.txt" -TotalCount 1).Trim() } elseif (Test-Path "$To\heavy.exe") { 'without a version' } else { 'nothing' }
if ($Check) { Write-Output "installed in ${To}: $there; this skill: $version$(if ($there -eq $version) { ', the same' })"; exit 0 }

# Built and tried in a folder beside the old programs, so a failure leaves those alone.
$new = Join-Path $To "new-$PID"
$null = New-Item -ItemType Directory -Force "$new\state"
try {
    $common = '/nologo', '/optimize', '/warnaserror', '/codepage:65001', '/r:System.Management.dll'
    $wpf = 'PresentationFramework.dll', 'PresentationCore.dll', 'WindowsBase.dll' | ForEach-Object { "/r:$net\WPF\$_" }
    Push-Location $from
    try {
        & "$net\csc.exe" @common "/out:$new\heavy.exe" @queue
        if ($LASTEXITCODE) { throw 'heavy.exe does not compile' }
        & "$net\csc.exe" @common /target:winexe /main:Panel /win32icon:load.ico /resource:Panel.xaml /r:System.Xaml.dll @wpf "/out:$new\load.exe" @panel @queue
        if ($LASTEXITCODE) { throw 'load.exe does not compile' }
    } finally { Pop-Location }

    $before = $env:HEAVY_HOME
    $env:HEAVY_HOME = $new
    try { $said = & "$new\heavy.exe" run --name 'install: trial' --min-free 0 --wait 0.5 -- cmd.exe /c exit 7; $code = $LASTEXITCODE }
    catch { $said = $_.Exception.Message; $code = 'none' }
    finally { $env:HEAVY_HOME = $before }
    if ($code -ne 7) { throw "a trial job did not run (exit $code): $said. Smart App Control or a virus scanner may block programs that were built here." }

    # A running program can be renamed, not overwritten. heavy.ps1 calls the heavy.exe beside it, so the two change together.
    function Set-Installed($file, $source) {
        $at = "$To\$file"
        if (-not (Test-Path $at)) { Move-Item $source $at; return }
        $aside = $at -replace '(\.\w+)$', ('.old' + (Get-Random -Maximum 99999) + '$1')
        [IO.File]::Replace($source, $at, $aside)
    }
    Get-ChildItem $To -File | Where-Object Name -match '^(heavy|load|README)\.old\d+\.\w+$' | Remove-Item -Force -ErrorAction SilentlyContinue   # those still in use stay
    foreach ($f in 'heavy.ps1', 'README.md') { Copy-Item "$from\$f" "$new\$f" }
    foreach ($f in 'heavy.exe', 'heavy.ps1', 'load.exe', 'README.md') { Set-Installed $f "$new\$f" }
    Get-ChildItem $To -File | Where-Object Name -match '^(heavy|load|README)\.old\d+\.\w+$' | Remove-Item -Force -ErrorAction SilentlyContinue
    foreach ($f in 'games.txt', 'locks.txt') { if (-not (Test-Path "$To\$f")) { Copy-Item "$from\$f" "$To\$f" } }
    Set-Content "$To\version.txt" $version -Encoding ascii
}
catch { Write-Output "Not installed: $($_.Exception.Message) If it stopped halfway, run it again."; exit 1 }
finally { Remove-Item $new -Recurse -Force -ErrorAction SilentlyContinue }
Write-Output "Installed $version in $To (before: $there)."
$open = @(Get-Process load -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$To\*" })
if ($open) { Write-Output 'The Load panel is open and still the old one: close it and open it again.' }

if ($ShortcutIn) {
    $dir = if ($ShortcutIn -eq 'Desktop') { [Environment]::GetFolderPath('Desktop') } else { (Resolve-Path $ShortcutIn).Path }
    $link = Join-Path $dir 'Load.lnk'
    if (Test-Path $link) { Write-Output "Kept the shortcut $link." }
    else {
        $s = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
        $s.TargetPath = "$To\load.exe"; $s.WorkingDirectory = $To; $s.Description = 'How much the heavy jobs may load this PC'; $s.Save()
        Write-Output "Made the shortcut $link."
    }
}
exit 0
