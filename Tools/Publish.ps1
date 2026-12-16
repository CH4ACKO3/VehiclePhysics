param([ValidateSet('verify','bootstrap','publish')][string]$Mode='verify')
$ErrorActionPreference='Stop'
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
$login=@('+@ShutdownOnFailedCommand','1','+@NoPromptForPassword','1','+login',$env:STEAM_USERNAME)
$probe=& "$steam/steamcmd.exe" @login +quit 2>&1
if ($LASTEXITCODE -or ($probe -join " ") -notmatch 'Waiting for user info\.\.\.\s*OK') { throw 'Refresh the SteamCMD session' }
if ($Mode -eq 'verify') { return }
$visibility=if ($Mode -eq 'bootstrap') { 2 } else { 0 }
$root=$PWD.Path.Replace('\','/')
$vdf=@"
"workshopitem"
{
  "appid" "294100"
  "publishedfileid" "$id"
  "visibility" "$visibility"
  "title" "Vehicle Physics"
  "contentfolder" "$root/VehiclePhysics"
  "previewfile" "$root/Workshop/Preview.gif"
  "changenote" "$env:GITHUB_REF_NAME"
}
"@
$vdf | Set-Content upload.vdf -Encoding utf8NoBOM
$output=& "$steam/steamcmd.exe" @login +workshop_build_item "$root/upload.vdf" +quit 2>&1
$code=$LASTEXITCODE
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
