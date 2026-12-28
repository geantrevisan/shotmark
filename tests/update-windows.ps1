# Updates on a real Windows: the published 1.2.1 becomes this version, and this version is updated while it is open.
#   pwsh tests/update-windows.ps1 -Setup path\ShotMark-Setup.exe
param([Parameter(Mandatory)][string]$Setup, [string]$Old = '1.2.1')
$ErrorActionPreference = 'Stop'
$Setup = (Resolve-Path $Setup).Path
$log = "$env:LOCALAPPDATA\ShotMark\logs\shotmark.log"
$settings = "$env:APPDATA\ShotMark\settings.json"
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$icon = "$([Environment]::GetFolderPath('Desktop'))\ShotMark.lnk"
$script:failures = 0
function Check([bool]$ok, [string]$what) { Write-Host ("{0} {1}" -f $(if ($ok) { 'OK  ' } else { 'FAIL' }), $what); if (-not $ok) { $script:failures++ } }
function Wait([scriptblock]$cond, [int]$seconds = 60) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.Elapsed.TotalSeconds -lt $seconds) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 200 }
  return [bool](& $cond)
}
function App { @(Get-Process ShotMark -ErrorAction SilentlyContinue) }
function Starts([string]$version) { if (Test-Path $log) { @(Select-String -Path $log -Pattern "ShotMark iniciado (versão $version" -SimpleMatch).Count } else { 0 } }
function Setup([string]$file, [string[]]$arguments) {
  $p = Start-Process $file -ArgumentList $arguments -PassThru
  if (-not $p.WaitForExit(180000)) { $p.Kill(); return -1 }
  return $p.ExitCode
}
function RunValue { (Get-ItemProperty $run -ErrorAction SilentlyContinue).ShotMark }

$published = "$env:TEMP\ShotMark-Setup-$Old.exe"
Invoke-WebRequest "https://github.com/geantrevisan/shotmark/releases/download/v$Old/ShotMark-Setup-$Old.exe" -OutFile $published
App | Stop-Process -Force; Start-Sleep 1
Remove-Item $settings -ErrorAction SilentlyContinue
$before = Starts "$Old."
Check ((Setup $published @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER')) -eq 0) "a versão $Old é instalada"
Check (Wait { (Starts "$Old.") -gt $before }) "a versão $Old abre"
Check (Wait { Test-Path $settings } 20) 'as configurações existem'
Start-Sleep 2; App | Stop-Process -Force; Start-Sleep 1

# The user's own choices: they must survive.
$s = Get-Content $settings -Raw | ConvertFrom-Json
$s.JpegQuality = 71; $s.StartWithWindows = $false
$s | ConvertTo-Json -Depth 9 | Set-Content $settings -Encoding utf8
$hotkeys = ($s.RegionHotkey, $s.WindowHotkey, $s.FullScreenHotkey, $s.RepeatHotkey, $s.DelayedHotkey) | ConvertTo-Json -Compress
Remove-ItemProperty $run -Name ShotMark -ErrorAction SilentlyContinue
Remove-Item $icon -ErrorAction SilentlyContinue

# What 1.2.1 does: it quits, and the new setup opens the new version at the end.
$new = (Get-Item $Setup).VersionInfo.ProductVersion.Trim()
$total = @(Select-String -Path $log -Pattern 'ShotMark iniciado' -SimpleMatch).Count
Check ((Setup $Setup @('/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS')) -eq 0) "atualização da $Old para esta versão ($new)"
Check (Wait { @(Select-String -Path $log -Pattern 'ShotMark iniciado' -SimpleMatch).Count -gt $total }) 'a versão nova abre sozinha'
Check ((Starts "$Old.") -eq $before + 1) 'quem abriu foi a versão nova'
Start-Sleep 5
$s = Get-Content $settings -Raw | ConvertFrom-Json
Check ($s.JpegQuality -eq 71) 'as configurações são mantidas'
Check ((($s.RegionHotkey, $s.WindowHotkey, $s.FullScreenHotkey, $s.RepeatHotkey, $s.DelayedHotkey) | ConvertTo-Json -Compress) -eq $hotkeys) 'os atalhos são mantidos'
Check (-not (RunValue)) 'não religa "Iniciar com o Windows"'
Check (-not (Test-Path $icon)) 'não recria o ícone da área de trabalho'

# From now on the app stays open and the setup closes it.
$pids = @(App | ForEach-Object Id)
Check ($pids.Count -eq 1) "uma cópia aberta ($($pids.Count))"
$total = @(Select-String -Path $log -Pattern 'ShotMark iniciado' -SimpleMatch).Count
Check ((Setup $Setup @('/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS', '/MERGETASKS="!startup,!desktopicon"')) -eq 0) 'atualização com o ShotMark aberto'
Check (Wait { @(Select-String -Path $log -Pattern 'ShotMark iniciado' -SimpleMatch).Count -gt $total }) 'o ShotMark reabre'
Start-Sleep 2
$now = App
Check ($now.Count -eq 1 -and $pids -notcontains $now[0].Id) 'a cópia antiga foi fechada'
Check (-not (Select-String -Path $log -Pattern 'atualização não foi concluída' -SimpleMatch -Quiet)) 'sem aviso de falha'
Check (@(Select-String -Path $log -Pattern ' ERROR ' -SimpleMatch).Count -eq 0) 'log sem erros'
App | Stop-Process -Force
Get-Content $log | Select-Object -Last 15
if ($script:failures) { Write-Host "E2E FAIL: $($script:failures)"; exit 1 }
Write-Host 'E2E OK'
