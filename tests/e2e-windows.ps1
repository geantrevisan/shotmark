# End-to-end test on a real Windows desktop: drives the released executable with the keyboard and the mouse,
# exactly as a user would, and checks windows, clipboard and files.
#   pwsh tests/e2e-windows.ps1 -Exe path\ShotMark.exe [-Out folder]
param([Parameter(Mandatory)][string]$Exe, [string]$Out = "e2e-out")
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text; using System.Threading;
public static class Ui {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Explicit)] struct U { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
  [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public U u; }
  delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] i, int size);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int size, flags; public IntPtr cursor; public int x, y; }
  [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO c);
  /// 0: hidden, 1: showing, 2: suppressed (no mouse).
  public static int CursorState() { var c = new CURSORINFO(); c.size = Marshal.SizeOf(typeof(CURSORINFO)); GetCursorInfo(ref c); return c.flags; }
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
  [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr process, uint flags);
  static void Key(ushort vk, bool up) {
    var i = new INPUT { type = 1 }; i.u.ki.vk = vk; i.u.ki.flags = (up ? 2u : 0u) | (vk == 0x2C ? 1u : 0u);
    if (SendInput(1, new[] { i }, Marshal.SizeOf(typeof(INPUT))) != 1) throw new Exception("SendInput: " + Marshal.GetLastWin32Error());
  }
  public static void Down(int key) { Key((ushort)key, false); Thread.Sleep(15); }
  public static void Up(int key) { Key((ushort)key, true); Thread.Sleep(15); }
  public static void Press(params int[] keys) {
    foreach (int k in keys) { Key((ushort)k, false); Thread.Sleep(15); }
    for (int n = keys.Length - 1; n >= 0; n--) { Key((ushort)keys[n], true); Thread.Sleep(15); }
  }
  public static void Hold(int key, int repeats) { for (int n = 0; n < repeats; n++) { Key((ushort)key, false); Thread.Sleep(n == 0 ? 300 : 33); } Key((ushort)key, true); }
  static void Mouse(uint flags) { var i = new INPUT { type = 0 }; i.u.mi.flags = flags; SendInput(1, new[] { i }, Marshal.SizeOf(typeof(INPUT))); }
  public static void Drag(int x1, int y1, int x2, int y2) {
    SetCursorPos(x1, y1); Thread.Sleep(80); Mouse(2); Thread.Sleep(50);
    for (int n = 1; n <= 12; n++) { SetCursorPos(x1 + (x2 - x1) * n / 12, y1 + (y2 - y1) * n / 12); Mouse(1); Thread.Sleep(15); }
    Thread.Sleep(50); Mouse(4);
  }
  public static void Click(int x, int y) { SetCursorPos(x, y); Thread.Sleep(80); Mouse(2); Thread.Sleep(30); Mouse(4); }
  public sealed class Win { public IntPtr Handle; public string Title, Class; public int X, Y, W, H; public override string ToString() { return Class + " '" + Title + "' " + W + "x" + H + "+" + X + "+" + Y; } }
  public static Win[] Windows(int pid) {
    var list = new List<Win>();
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p != pid || !IsWindowVisible(h)) return true;
      RECT r; GetWindowRect(h, out r); if (r.R - r.L < 20 || r.B - r.T < 20) return true;
      var t = new StringBuilder(300); GetWindowText(h, t, 300); var c = new StringBuilder(300); GetClassName(h, c, 300);
      list.Add(new Win { Handle = h, Title = t.ToString(), Class = c.ToString(), X = r.L, Y = r.T, W = r.R - r.L, H = r.B - r.T }); return true; }, IntPtr.Zero);
    return list.ToArray();
  }
}
'@
[Ui]::SetProcessDPIAware() | Out-Null
$PRINT = 0x2C; $ESC = 0x1B; $ENTER = 0x0D; $CTRL = 0x11; $SHIFT = 0x10; $ALT = 0x12; $X = 0x58; $C = 0x43; $S = 0x53; $T = 0x54; $V = 0x56; $G = 0x47; $WIN = 0x5B
$screen = [System.Windows.Forms.SystemInformation]::VirtualScreen
$script:failures = @()
function Check([bool]$ok, [string]$what) {
  Write-Host ("{0} {1}" -f $(if ($ok) { 'OK  ' } else { 'FAIL' }), $what)
  if (-not $ok) { $script:failures += $what; Shot ("falha-{0:00}" -f $script:failures.Count) }
}
function Shot([string]$name) {
  $b = New-Object System.Drawing.Bitmap $screen.Width, $screen.Height
  $g = [System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen($screen.X, $screen.Y, 0, 0, $b.Size); $b.Save("$Out\$name.png"); $g.Dispose(); $b.Dispose()
}
function Wait([scriptblock]$cond, [int]$ms = 6000) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $ms) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 25 }
  return [bool](& $cond)
}
# Windows lets one program at a time use the clipboard: while ShotMark is writing to it, reading fails and has to be retried.
function Clip([scriptblock]$use) {
  for ($n = 1; ; $n++) {
    try { return (& $use) }
    catch [System.Management.Automation.MethodInvocationException] {
      if ($n -ge 20 -or $_.Exception.InnerException -isnot [System.Runtime.InteropServices.ExternalException]) { throw }
      Start-Sleep -Milliseconds 100
    }
  }
}
function Wins { [Ui]::Windows($script:app.Id) }
function Overlays { @(Wins | Where-Object { $_.W -ge $screen.Width -and $_.H -ge $screen.Height }) }
function Editors { @(Wins | Where-Object { $_.Title -like '*ShotMark*' -and $_.W -gt 400 -and $_.W -lt ($screen.Width + 40) -and $_.Class -like 'Avalonia*' -and (Overlays).Handle -notcontains $_.Handle }) }
function Dialogs { @(Wins | Where-Object { $_.Class -eq '#32770' }) }
function CloseOverlay { [Ui]::Press($ESC); Wait { (Overlays).Count -eq 0 } | Out-Null; Start-Sleep -Milliseconds 300 }
function Captures { @(Get-ChildItem "$([Environment]::GetFolderPath('MyPictures'))\ShotMark" -Filter *.smk -ErrorAction SilentlyContinue) }
function Select-Area { [Ui]::Drag(120, 120, 520, 420); Start-Sleep -Milliseconds 500 }

# Something recognizable to capture: a window with four flat colors.
$target = Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-Command', @"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
`$f = New-Object System.Windows.Forms.Form; `$f.Text = 'Alvo'; `$f.StartPosition = 'Manual'; `$f.Location = '100,100'; `$f.Size = '600,450'; `$f.FormBorderStyle = 'None'; `$f.BackColor = 'White'
`$i = 0; foreach (`$c in 'Red','Lime','Blue','Yellow') { `$p = New-Object System.Windows.Forms.Panel; `$p.BackColor = `$c; `$p.SetBounds(20 + 210 * (`$i % 2), 20 + 160 * [Math]::Floor(`$i / 2), 210, 160); `$f.Controls.Add(`$p); `$i++ }
`$l = New-Object System.Windows.Forms.Label; `$l.Text = 'TESTE 123'; `$l.Font = New-Object System.Drawing.Font('Arial', 18); `$l.SetBounds(445, 30, 150, 50); `$f.Controls.Add(`$l)
`$m = New-Object System.Windows.Forms.Panel; `$m.BackColor = 'Black'; `$m.SetBounds(170, 170, 20, 20); `$f.Controls.Add(`$m); `$m.BringToFront()
`$t = New-Object System.Windows.Forms.Timer; `$t.Interval = 200; `$t.Add_Tick({ `$m.Left = 170 + (`$m.Left - 170 + 10) % 100 }); `$t.Start()
[System.Windows.Forms.Application]::Run(`$f)
"@
Start-Sleep 4
$log = "$env:LOCALAPPDATA\ShotMark\logs\shotmark.log"
$script:app = $null
try {
  $script:app = Start-Process $Exe -ArgumentList '--tray' -PassThru
  Check (Wait { (Test-Path $log) -and (Select-String -Path $log -Pattern 'ShotMark iniciado' -Quiet) } 40000) 'o app abre'
  Start-Sleep 3
  Shot '01-inicio'

  [Ui]::Press($PRINT)
  Check (Wait { (Overlays).Count -eq 1 }) 'Print Screen abre a seleção'
  Start-Sleep -Milliseconds 600; Shot '02-selecao'
  Select-Area; Shot '03-barra-de-acoes'
  (Clip { [System.Windows.Forms.Clipboard]::Clear() })
  $before = (Captures).Count
  [Ui]::Press($CTRL, $C)
  Check (Wait { (Clip { [System.Windows.Forms.Clipboard]::ContainsImage() }) }) 'Ctrl+C coloca a imagem na área de transferência'
  $img = (Clip { [System.Windows.Forms.Clipboard]::GetImage() })
  if ($img) {
    $img.Save("$Out\04-colado.png")
    $p = ([System.Drawing.Bitmap]$img)
    Check ([Math]::Abs($p.Width - 401) -le 2 -and [Math]::Abs($p.Height - 301) -le 2) "tamanho da captura ($($p.Width)x$($p.Height))"
    $c1 = $p.GetPixel(50, 50); $c2 = $p.GetPixel(300, 50); $c3 = $p.GetPixel(50, 250); $c4 = $p.GetPixel(300, 250)
    Check ($c1.R -gt 240 -and $c1.G -lt 15 -and $c2.G -gt 240 -and $c2.R -lt 15 -and $c3.B -gt 240 -and $c4.R -gt 240 -and $c4.G -gt 240 -and $c4.B -lt 15) "cores da captura ($c1 $c2 $c3 $c4)"
  }
  Check (Wait { (Captures).Count -eq $before + 1 }) 'a captura vai para a biblioteca'

  # Win+Shift+S is ShotMark's: neither the Snipping Tool nor the Start menu may show up, whatever the order of the keys.
  function SnippingTool { @(Get-Process -Name SnippingTool, ScreenClippingHost, ScreenSketch -ErrorAction SilentlyContinue).Count -gt 0 }
  function Front { $p = 0; [Ui]::GetWindowThreadProcessId([Ui]::GetForegroundWindow(), [ref]$p) | Out-Null; (Get-Process -Id $p -ErrorAction SilentlyContinue).ProcessName }
  $snipBefore = SnippingTool
  foreach ($keys in @(, @($WIN, $SHIFT, $S)) + @(, @($SHIFT, $WIN, $S))) {
    [Ui]::Press($keys)
    Check (Wait { (Overlays).Count -eq 1 }) "Win+Shift+S abre a seleção ($($keys -join ' '))"
    Start-Sleep 1
    Check ((Front) -eq 'ShotMark') "a seleção fica na frente, sem o menu Iniciar ($(Front))"
    CloseOverlay
    Check ((Overlays).Count -eq 0) 'Esc fecha a seleção aberta com Win+Shift+S'
  }
  Check ($snipBefore -or -not (SnippingTool)) 'a Ferramenta de Captura do Windows não abre'
  # Win and Shift released first, S still held and repeating.
  [Ui]::Down($WIN); [Ui]::Down($SHIFT); [Ui]::Down($S); [Ui]::Up($SHIFT); [Ui]::Up($WIN); [Ui]::Hold($S, 20); Start-Sleep 1
  Check ((Overlays).Count -eq 1 -and (Dialogs).Count -eq 0) 'Win+Shift+S com o S segurado abre uma seleção só'
  Shot '04b-win-shift-s'
  CloseOverlay

  [Ui]::Press($CTRL, $SHIFT, $X)
  Check (Wait { (Overlays).Count -eq 1 }) 'Ctrl+Shift+X abre a seleção'
  Select-Area; [Ui]::Press($CTRL, $S)
  Check (Wait { (Dialogs).Count -ge 1 }) 'Ctrl+S abre a janela Salvar'
  Start-Sleep 1; Shot '05-salvar'
  [Ui]::Press($CTRL, $SHIFT, $X)
  Check (Wait { (Overlays).Count -eq 1 }) 'o atalho funciona com a janela Salvar aberta'
  CloseOverlay
  foreach ($d in Dialogs) { [Ui]::PostMessage($d.Handle, 0x10, 0, 0) | Out-Null }
  Check (Wait { (Dialogs).Count -eq 0 }) 'a janela Salvar fecha'
  Start-Sleep 1

  [Ui]::Press($PRINT); Wait { (Overlays).Count -eq 1 } | Out-Null; Start-Sleep 1
  $old = (Overlays)[0].Handle
  [Ui]::Press($PRINT)
  Check (Wait { $o = Overlays; $o.Count -eq 1 -and $o[0].Handle -ne $old }) 'Print Screen substitui uma seleção esquecida aberta'
  CloseOverlay

  [Ui]::Hold($PRINT, 25); Start-Sleep 1
  Check ((Overlays).Count -eq 1) 'Print Screen segurado abre uma seleção só'
  CloseOverlay

  Start-Sleep 22
  [Ui]::Press($PRINT)
  Check (Wait { (Overlays).Count -eq 1 }) 'Print Screen funciona depois de o gancho ser renovado'
  Select-Area; [Ui]::Press($ENTER)
  Check (Wait { (Editors).Count -ge 1 } 10000) 'Enter abre o editor'
  Start-Sleep 2; Shot '06-editor'
  $e = (Editors)[0]; $cx = $e.X + [int]($e.W / 2); $cy = $e.Y + [int]($e.H / 2)
  [Ui]::Drag($cx - 60, $cy - 40, $cx + 60, $cy + 30)
  $file = Captures | Sort-Object LastWriteTime | Select-Object -Last 1
  $stamp = $file.LastWriteTimeUtc
  Check (Wait { (Get-Item $file.FullName).LastWriteTimeUtc -gt $stamp } 10000) 'a anotação é salva sozinha'
  Shot '07-anotacao'
  [Ui]::PostMessage($e.Handle, 0x10, 0, 0) | Out-Null
  Check (Wait { (Editors).Count -eq 0 }) 'o editor fecha e o app continua na bandeja'
  Check (-not $script:app.HasExited) 'o app continua aberto'

  # Text straight from the screen (only where Windows has an OCR language).
  $ocr = & powershell -NoProfile -Command '[Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]::AvailableRecognizerLanguages.Count'
  Write-Host "idiomas de OCR: $ocr"
  if ([int]$ocr -gt 0) {
    (Clip { [System.Windows.Forms.Clipboard]::Clear() })
    [Ui]::Press($PRINT); Wait { (Overlays).Count -eq 1 } | Out-Null; Start-Sleep -Milliseconds 400
    [Ui]::Drag(542, 112, 690, 200); Start-Sleep -Milliseconds 400; [Ui]::Press($T)
    Check (Wait { (Clip { [System.Windows.Forms.Clipboard]::GetText() }) -match 'TESTE' } 15000) "Texto copia o texto da tela ('$((Clip { [System.Windows.Forms.Clipboard]::GetText() }))')"
    Start-Sleep 1; Shot '08-texto'
  }

  # The card shown after copying: its buttons work even with the tooltip open, near the bottom of the screen.
  function Cards { @(Wins | Where-Object { $_.Class -like 'Avalonia*' -and $_.W -lt 500 -and $_.H -lt 260 -and $_.H -gt 60 -and $_.Y -gt $screen.Height / 2 }) }
  Wait { (Cards).Count -eq 0 } 15000 | Out-Null
  [Ui]::Press($PRINT); Wait { (Overlays).Count -eq 1 } | Out-Null; Start-Sleep -Milliseconds 400
  Select-Area; [Ui]::Press($CTRL, $C)
  $ok = Wait { (Cards).Count -ge 1 }
  Check $ok 'o cartão aparece depois de copiar'
  if ($ok) {
    Start-Sleep 1; $k = (Cards)[0]
    [Ui]::SetCursorPos($k.X + [int]($k.W * 0.15), $k.Y + [int]($k.H * 0.75)) | Out-Null; Start-Sleep -Milliseconds 200
    [Ui]::SetCursorPos($k.X + [int]($k.W * 0.15), $k.Y + [int]($k.H * 0.80)) | Out-Null; Start-Sleep -Milliseconds 1500
    Shot '08b-cartao-com-dica'
    [Ui]::Click($k.X + [int]($k.W * 0.15), $k.Y + [int]($k.H * 0.80))
    $ok = Wait { (Editors).Count -ge 1 } 10000
    Check $ok 'Editar no cartão abre o editor, com a dica do botão aberta'
    if ($ok) {
      Start-Sleep 2; $e = (Editors)[0]
      [Ui]::Click($e.X + [int]($e.W / 2), $e.Y + [int]($e.H / 2)); Start-Sleep -Milliseconds 300
      [Ui]::Press($CTRL, 0xBC) # Ctrl+, opens the settings, if there is such a key
      function Settings { @(Wins | Where-Object { $_.Title -like 'Configura*' }) }
      if (-not (Wait { (Settings).Count -eq 1 } 1500)) { [Ui]::Click($e.X + $e.W - 28, $e.Y + 52) }
      $ok = Wait { (Settings).Count -eq 1 }
      Start-Sleep 1; Shot '08c-configuracoes'
      Check $ok 'as Configurações abrem'
      [Ui]::Press($ESC)
      Check (Wait { (Settings).Count -eq 0 }) 'Esc fecha as Configurações'
      [Ui]::PostMessage($e.Handle, 0x10, 0, 0) | Out-Null
      Check (Wait { (Editors).Count -eq 0 }) 'o editor aberto pelo cartão fecha'
    }
  }

  # A real recording, stopped with Print Screen.
  function LogCount([string]$text) { @(Select-String -Path $log -Pattern $text -SimpleMatch).Count }
  foreach ($kind in @(@{ Key = $V; Ext = 'mp4' }, @{ Key = $G; Ext = 'gif' })) {
    $started = LogCount 'Gravação iniciada'; $ended = LogCount 'Gravação concluída'
    [Ui]::Press($PRINT); Wait { (Overlays).Count -eq 1 } | Out-Null; Start-Sleep -Milliseconds 400
    Select-Area; [Ui]::Press($kind.Key)
    $ok = Wait { (LogCount 'Gravação iniciada') -gt $started } 15000
    Check $ok "a gravação em $($kind.Ext) começa"
    if (-not $ok) { continue }
    foreach ($n in 1..16) { [Ui]::SetCursorPos(150 + 20 * $n, 200 + 8 * $n) | Out-Null; Start-Sleep -Milliseconds 250 }
    Write-Host "ponteiro do mouse: $([Ui]::CursorState()) (1 = visível)"
    Shot "09-gravando-$($kind.Ext)"
    [Ui]::Press($PRINT)
    Check (Wait { (LogCount 'Gravação concluída') -gt $ended } 20000) "Print Screen termina a gravação em $($kind.Ext)"
    $rec = Get-ChildItem "$([Environment]::GetFolderPath('MyPictures'))\ShotMark\Gravações" -Filter "*.$($kind.Ext)" | Sort-Object LastWriteTime | Select-Object -Last 1
    if ($rec) { Copy-Item $rec.FullName "$Out\gravacao.$($kind.Ext)" }
    if ($kind.Ext -eq 'mp4' -and $rec) {
      $item = (New-Object -ComObject Shell.Application).Namespace($rec.DirectoryName).ParseName($rec.Name)
      $secs = [double]$item.ExtendedProperty('System.Media.Duration') / 1e7
      Check ($secs -gt 3 -and $secs -lt 7) ("duração do vídeo ({0:0.0} s, {1:0} KB)" -f $secs, ($rec.Length / 1KB))
    }
    elseif ($rec) {
      $gif = [System.Drawing.Image]::FromFile($rec.FullName)
      $frames = $gif.GetFrameCount([System.Drawing.Imaging.FrameDimension]::Time); $gif.Dispose()
      Check ($frames -ge 10) "GIF gravado com movimento ($frames quadros, $($rec.Length) bytes)"
    }
    Start-Sleep 1
  }
  Shot '10-depois-da-gravacao'

  # Speed and leaks over many captures.
  $times = @(); $gdi0 = 0; $mem0 = 0
  foreach ($n in 1..20) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); [Ui]::Press($PRINT)
    if (-not (Wait { (Overlays).Count -eq 1 })) { Check $false "captura $n de 20"; break }
    $times += $sw.ElapsedMilliseconds
    Start-Sleep -Milliseconds 250; [Ui]::Drag(120, 120, 520, 420); Start-Sleep -Milliseconds 200; [Ui]::Press($CTRL, $C)
    Wait { (Overlays).Count -eq 0 } | Out-Null; Start-Sleep -Milliseconds 700
    if ($n -eq 5) { $script:app.Refresh(); $gdi0 = [Ui]::GetGuiResources($script:app.Handle, 0) + [Ui]::GetGuiResources($script:app.Handle, 1); $mem0 = $script:app.PrivateMemorySize64 }
  }
  $script:app.Refresh()
  $gdi = [Ui]::GetGuiResources($script:app.Handle, 0) + [Ui]::GetGuiResources($script:app.Handle, 1)
  Write-Host ("tecla -> seleção: mediana {0} ms (mín {1}, máx {2}); GDI+USER {3} -> {4}; memória {5:0} -> {6:0} MB; handles {7}" -f ($times | Sort-Object)[[int]($times.Count / 2)], ($times | Measure-Object -Minimum).Minimum, ($times | Measure-Object -Maximum).Maximum, $gdi0, $gdi, ($mem0 / 1MB), ($script:app.PrivateMemorySize64 / 1MB), $script:app.HandleCount)
  Check ($gdi -le $gdi0 + 30) "sem vazamento de objetos do Windows ($gdi0 -> $gdi)"
  $errors = @(Select-String -Path $log -Pattern ' ERROR ' -SimpleMatch)
  Check ($errors.Count -eq 0) "log sem erros ($($errors.Count))"

  # Turned off in the settings, Win+Shift+S goes back to Windows; Print Screen stays with ShotMark.
  $script:app.Kill(); $script:app.WaitForExit()
  $file = "$env:APPDATA\ShotMark\settings.json"
  $json = Get-Content $file -Raw | ConvertFrom-Json
  Check ($json.UseWinShiftS -eq $true) 'Win+Shift+S vem ligado'
  $json.UseWinShiftS = $false; $json | ConvertTo-Json -Depth 5 | Set-Content $file
  $starts = LogCount 'ShotMark iniciado'
  $script:app = Start-Process $Exe -ArgumentList '--tray' -PassThru
  Check (Wait { (LogCount 'ShotMark iniciado') -gt $starts } 40000) 'o app abre de novo'
  Start-Sleep 3
  [Ui]::Press($PRINT)
  Check (Wait { (Overlays).Count -eq 1 }) 'com Win+Shift+S desligado, Print Screen continua funcionando'
  CloseOverlay
  [Ui]::Press($WIN, $SHIFT, $S); Start-Sleep 3
  Check ((Overlays).Count -eq 0) 'com a opção desligada, Win+Shift+S não abre o ShotMark'
  Shot '11-win-shift-s-do-windows'; Write-Host "Ferramenta de Captura aberta: $(SnippingTool); na frente: $(Front)"
}
finally {
  if ($script:app -and -not $script:app.HasExited) { $script:app.Kill() }
  if ($target -and -not $target.HasExited) { $target.Kill() }
  if (Test-Path $log) { Copy-Item $log "$Out\shotmark.log"; Get-Content $log | Select-Object -Last 40 }
}
if ($script:failures.Count) { Write-Host "E2E FAIL: $($script:failures.Count)"; exit 1 }
Write-Host 'E2E OK'
