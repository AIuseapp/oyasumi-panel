# おやすみパネルをインストール (更新もこれで OK。パネルの「更新」ボタンもこれを使う)
#  - Oyasumi.cs を Windows 標準の C# コンパイラでビルドして %LOCALAPPDATA%\Programs\Oyasumi に置く
#  - スタートメニューとデスクトップに「おやすみパネル」を作る
#  - 起動する (PC起動時の自動起動は、パネルを右クリック →「PC起動時に自動で出す」)
#  - 記録: %TEMP%\oyasumi-install.log
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Oyasumi'
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
try { Start-Transcript -Path (Join-Path $env:TEMP 'oyasumi-install.log') -Force | Out-Null } catch { }
if (-not (Test-Path (Join-Path $here 'Oyasumi.cs'))) { throw "Oyasumi.cs が install.ps1 と同じフォルダにありません" }

# 先にビルドする (失敗しても今のパネルはそのまま)
$newExe = Join-Path $here 'Oyasumi.new.exe'
$iconArg = @()
if (Test-Path "$here\Oyasumi.ico") { $iconArg = @("/win32icon:$here\Oyasumi.ico") }
& $csc /nologo /target:winexe /optimize+ /codepage:65001 @iconArg `
    /out:"$newExe" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    "$here\Oyasumi.cs"
if ($LASTEXITCODE -ne 0) { throw "ビルドに失敗しました" }

# 動いているパネルを閉じて入れ替える
Get-Process Oyasumi -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item $newExe "$dest\Oyasumi.exe" -Force
Remove-Item $newExe -ErrorAction SilentlyContinue
foreach ($f in @('Oyasumi.ico', 'uninstall.ps1', 'board_path.txt')) {
    if (Test-Path "$here\$f") { Copy-Item "$here\$f" $dest -Force }
}

# スタートメニューとデスクトップ
$sh = New-Object -ComObject WScript.Shell
foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $s = $sh.CreateShortcut((Join-Path $dir 'おやすみパネル.lnk'))
    $s.TargetPath = "$dest\Oyasumi.exe"
    $s.WorkingDirectory = $dest
    $s.Description = 'おやすみパネル'
    $s.IconLocation = "$dest\Oyasumi.exe,0"
    $s.Save()
}

# 以前に自動起動を登録していたら、新しい場所に向け直す
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty $run -Name OyasumiPanel -ErrorAction SilentlyContinue) {
    Set-ItemProperty $run -Name OyasumiPanel -Value "`"$dest\Oyasumi.exe`""
}

Start-Process "$dest\Oyasumi.exe"
"インストールしました: $dest\Oyasumi.exe"
"スタートメニューとデスクトップに「おやすみパネル」を作りました。"
try { Stop-Transcript | Out-Null } catch { }
