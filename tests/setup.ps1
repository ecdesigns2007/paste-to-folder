# Installs, updates and uninstalls quietly, checking what's left on the system each time.
# This changes the current user's real install and deletes its settings, so it's meant for CI.
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'

$dir = "$env:LOCALAPPDATA\Programs\PasteToFolder"
$app = "$dir\PasteToFolder.exe"
$link = "$([Environment]::GetFolderPath('Programs'))\Paste to Folder.lnk"
$uninstall = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PasteToFolder'
$menu = 'HKCU:\Software\Classes\Directory\Background\shell\PasteToFolder'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Check($name, $ok) { if (-not $ok) { throw "FAILED: $name" }; "ok  $name" }
function Startup { (Get-ItemProperty $run -ErrorAction SilentlyContinue).PasteToFolder }
function Running { @(Get-Process PasteToFolder -ErrorAction SilentlyContinue | Where-Object Path -eq $app) }
function Setup($file, $arguments) {
    $p = Start-Process $file $arguments -PassThru
    $null = $p.Handle
    if (-not $p.WaitForExit(30000)) { $p.Kill(); throw "Timed out: $arguments" }
    if ($p.ExitCode -ne 0) { throw "Exit code $($p.ExitCode): $arguments" }
    Start-Sleep 2
}

# Browsers rename repeat downloads like this
$download = Join-Path ([IO.Path]::GetTempPath()) 'PasteToFolder (1).exe'
Copy-Item $Exe $download -Force
Remove-Item "$env:APPDATA\PasteToFolder" -Recurse -ErrorAction SilentlyContinue

Setup $download '--install --quiet'
Check 'installed copy matches' ((Get-FileHash $app).Hash -eq (Get-FileHash $Exe).Hash)
Check 'app is running' ((Running).Count -eq 1)
Check 'listed in installed apps' ((Get-ItemProperty $uninstall).DisplayName -eq 'Paste to Folder')
Check 'start menu shortcut' (Test-Path $link)
Check 'starts with Windows' ((Startup) -eq "`"$app`"")
Check 'right-click entry' ((Get-Item "$menu\command").GetValue('') -eq "`"$app`" --save `"%V`"")

$first = (Running)[0].Id
Remove-ItemProperty $run PasteToFolder
Setup $download '--install --quiet'
Check 'update replaced the running app' ((Running).Count -eq 1 -and (Running)[0].Id -ne $first)
Check 'update kept startup turned off' (-not (Startup))
Check 'update kept the right-click entry' (Test-Path $menu)

Remove-Item $download
Check 'survives deleting the download' ((Running).Count -eq 1 -and (Test-Path $app))

Setup $app '--uninstall --quiet'
for ($i = 0; $i -lt 20 -and (Test-Path $dir); $i++) { Start-Sleep -Milliseconds 500 }
Check 'app stopped' ((Running).Count -eq 0)
Check 'program folder removed' (-not (Test-Path $dir))
Check 'settings removed' (-not (Test-Path "$env:APPDATA\PasteToFolder"))
Check 'not listed in installed apps' (-not (Test-Path $uninstall))
Check 'shortcut, startup and right-click entries removed' (-not (Test-Path $link) -and -not (Startup) -and -not (Test-Path $menu))
