param([ValidateSet('verify','bootstrap','publish')][string]$Mode='verify')
$ErrorActionPreference='Stop'
. "$PSScriptRoot/SteamSession.ps1"
Set-Location "$PSScriptRoot/../artifacts"
$id=$env:WORKSHOP_ID
if ($Mode -eq 'bootstrap') {
    if ($id) { throw 'A Workshop item is already configured' }
    $id='0'
} elseif (($Mode -ne 'verify' -or $id) -and $id -notmatch '^[1-9][0-9]+$') { throw 'Set WORKSHOP_ID first' }
if (!$env:STEAM_USERNAME -or !$env:STEAM_CONFIG_VDF_BASE64 -or !$env:STEAM_REFRESH_TOKEN) { throw 'Missing Steam credentials' }
dotnet publisher/Publisher.dll check .
if ($LASTEXITCODE) { throw 'Workshop account or ownership check failed' }
$steam=Join-Path $env:RUNNER_TEMP 'publisher-steam'
New-Item $steam -ItemType Directory -Force | Out-Null
Invoke-WebRequest https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip -OutFile "$steam/steam.zip"
Expand-Archive "$steam/steam.zip" $steam
& "$steam/steamcmd.exe" +quit *> $null
if ($LASTEXITCODE -notin 0,7) { throw 'SteamCMD setup failed' }
[IO.File]::WriteAllBytes("$steam/config/config.vdf",[Convert]::FromBase64String($env:STEAM_CONFIG_VDF_BASE64))
Restore-SteamSession $steam
$login=@('+@ShutdownOnFailedCommand','1','+@NoPromptForPassword','1','+login',$env:STEAM_USERNAME)
Push-Location $steam
try { $probe=& "$steam/steamcmd.exe" @login +quit 2>&1 }
finally { Pop-Location }
$probeText=$probe -join " "
# Each job starts with a fresh SteamCMD directory. Its console progress text varies by build.
$accountId=76561198282827726L-76561197960265728L
$accepted=Select-String -LiteralPath "$steam/logs/connection_log.txt" -SimpleMatch "RecvMsgClientLogOnResponse() : [U:1:$accountId] 'OK'" -Quiet
if ($LASTEXITCODE -or !$accepted) {
    $cached=$probeText -match 'using cached credentials'
    $guard=$probeText -match 'Steam Guard|two.factor|AccountLogonDenied|confirm.*sign.in'
    $rejected=$probeText -match 'Invalid Password|InvalidPassword|Access Denied|Expired|Revoked'
    $timeout=$probeText -match 'timeout|timed out|No Connection'
    throw "SteamCMD login failed (exit $LASTEXITCODE, cached=$cached, guard=$guard, rejected=$rejected, timeout=$timeout). No upload attempted."
}
Save-SteamSession $steam
if ($Mode -eq 'verify') { return }
$visibility=if ($Mode -eq 'bootstrap') { 2 } else { 0 }
$root=$PWD.Path.Replace('\','/')
$note=(Get-Content Workshop/Changes.txt -Raw).Trim()
if (!$note.StartsWith("v$(([xml](Get-Content VehiclePhysics/About/About.xml -Raw)).ModMetaData.modVersion) ") -or $note -match '["\\\r\n]' -or $note.Length -gt 500) { throw 'Expected a short single-line change note' }
$vdf=@"
"workshopitem"
{
  "appid" "294100"
  "publishedfileid" "$id"
  "visibility" "$visibility"
  "title" "Vehicle Physics"
  "contentfolder" "$root/VehiclePhysics"
  "previewfile" "$root/Workshop/Preview.gif"
  "changenote" "$note"
}
"@
$vdf | Set-Content upload.vdf -Encoding utf8NoBOM
Push-Location $steam
try {
    $output=& "$steam/steamcmd.exe" @login +workshop_build_item "$root/upload.vdf" +quit 2>&1
    $code=$LASTEXITCODE
} finally { Pop-Location }
if (!$code) { Save-SteamSession $steam }
if ((Get-Content upload.vdf -Raw) -notmatch '"publishedfileid"\s+"([1-9][0-9]+)"') { throw 'No item ID returned. Inspect Workshop before retrying.' }
$actual=$Matches[1]
Write-Host "Workshop ID: $actual"
if ($Mode -eq 'bootstrap') { "Private item ID: $actual. Set repository variable WORKSHOP_ID before tagging." >> $env:GITHUB_STEP_SUMMARY }
$confirmed=Select-String -LiteralPath "$steam/logs/workshop_log.txt" -Pattern "Upload finished for workshop item ${actual} : OK\s*$" -Quiet
if ($code -or !$confirmed -or ($id -ne '0' -and $id -ne $actual)) { throw 'Workshop upload not confirmed' }
$env:WORKSHOP_ID=$actual
$env:EXPECTED_VISIBILITY="$visibility"
dotnet publisher/Publisher.dll publish .
if ($LASTEXITCODE) { throw 'Check the localized descriptions' }
