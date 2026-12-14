# おやすみパネルをアンインストール
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Oyasumi'
Get-Process Oyasumi -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name OyasumiPanel -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'おやすみパネル.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'おやすみパネル.lnk') -ErrorAction SilentlyContinue
Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
"アンインストールしました (OpenRGB はそのまま残っています)"
