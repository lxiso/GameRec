$ErrorActionPreference='Continue'
$out='C:\out'; mkdir $out -Force | Out-Null
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
function Shot($n){ try { $b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $m=New-Object Drawing.Bitmap $b.Width,$b.Height; $g=[Drawing.Graphics]::FromImage($m); $g.CopyFromScreen(0,0,0,0,$m.Size); $m.Save("$out\$n.png"); "shot $n $($b.Width)x$($b.Height)" } catch { "shot $n failed: $_" } }
$data="$env:APPDATA\ReClutch"; $videos=[Environment]::GetFolderPath('MyVideos')
"== before"; "data folders: " + (@('ReClutch','GameRec','RePlays') | % { "$_=$(Test-Path "$env:APPDATA\$_")" }); "videos: $videos ; Plays exists: $(Test-Path "$videos\Plays")"
Get-CimInstance Win32_VideoController | % { "video: $($_.Name)" }; "culture: $((Get-UICulture).Name)"
"webview2: " + (Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}' -EA SilentlyContinue).pv
Get-PSDrive -PSProvider FileSystem | % { "drive $($_.Name) used $([math]::Round(100*$_.Used/($_.Used+$_.Free+1)))%" }
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS='--remote-debugging-port=9222 --remote-allow-origins=*'
"== install"; $p=Start-Process C:\dl\ReClutchSetup.exe -PassThru
Start-Sleep 5; Shot '0-setup'
for($i=0;$i -lt 60 -and -not (Get-Process RePlays -EA SilentlyContinue);$i++){ Start-Sleep 1 }
"app process after $i s: " + (Get-Process RePlays -EA SilentlyContinue | % { "$($_.Id) $($_.Path) [$($_.MainWindowTitle)]" })
Start-Sleep 40; Shot '1-open'
node t/cdp.mjs
Start-Sleep 1; Shot '2-after'
"== processes"; Get-Process RePlays,msedgewebview2 -EA SilentlyContinue | % { "$($_.Name) $($_.Id) responding=$($_.Responding) [$($_.MainWindowTitle)]" }
"== startup shortcut"; Get-ChildItem "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup" -EA SilentlyContinue | % Name; Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -EA SilentlyContinue | Out-String
"== shortcuts"; Get-ChildItem "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\*ReClutch*","$([Environment]::GetFolderPath('Desktop'))\*.lnk" -EA SilentlyContinue | % FullName
"== Plays"; Get-ChildItem "$videos\Plays" -Recurse -EA SilentlyContinue | % FullName
"== data"; Get-ChildItem $data -EA SilentlyContinue | % { "$($_.Name) $($_.Length)" }
"== settings"; Get-Content "$data\userSettings.json"
"== log"; Get-Content "$data\logs.txt"
Copy-Item "$data\userSettings.json","$data\logs.txt" $out -EA SilentlyContinue
"== crash events"; Get-WinEvent -FilterHashtable @{LogName='Application';Level=2;StartTime=(Get-Date).AddMinutes(-10)} -EA SilentlyContinue | % { $_.ProviderName + ': ' + $_.Message.Substring(0,[math]::Min(600,$_.Message.Length)) }

foreach($n in '0-setup','1-open','2-after'){ $f="$out\$n.png"; if(Test-Path $f){ $i=[Drawing.Image]::FromFile($f); $s=New-Object IO.MemoryStream; $i.Save($s,[Drawing.Imaging.ImageFormat]::Jpeg); $b=[Convert]::ToBase64String($s.ToArray()); for($k=0;$k -lt $b.Length;$k+=4000){ "IMG|$n|"+$b.Substring($k,[math]::Min(4000,$b.Length-$k)) } } }
exit 0
