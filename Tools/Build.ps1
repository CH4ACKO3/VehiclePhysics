param([string]$WorkshopDir, [string]$Tag)
$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
$about=([xml](Get-Content About/About.xml -Raw)).ModMetaData
if ($Tag -and $Tag -cne "v$($about.modVersion)") { throw 'Tag must match About.xml modVersion' }
if ($Tag -and !(Get-Content Workshop/Changes.txt -Raw).StartsWith("$Tag ")) { throw 'Add a short release note for this tag in Workshop/Changes.txt' }
if (!$WorkshopDir) {
    $steam=Join-Path $env:RUNNER_TEMP 'steamcmd'
    New-Item $steam -ItemType Directory -Force | Out-Null
    Invoke-WebRequest https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip -OutFile "$steam/steam.zip"
    Expand-Archive "$steam/steam.zip" $steam -Force
    $WorkshopDir="$steam/steamapps/workshop/content/294100"
    for ($i=0; $i -lt 3; $i++) {
        & "$steam/steamcmd.exe" +login anonymous +workshop_download_item 294100 3014915404 validate +quit
        if ($LASTEXITCODE -eq 0 -and (Test-Path "$WorkshopDir/3014915404/1.7/Assemblies/Vehicles.dll")) { break }
    }
}
if (!(Test-Path "$WorkshopDir/3014915404/1.7/Assemblies/Vehicles.dll")) { throw 'Missing Vehicle Framework 1.7' }
$dest='artifacts/VehiclePhysics'
if (Test-Path artifacts) { throw 'Use a clean artifacts directory' }
dotnet build Source -c Release "-p:WorkshopDir=$WorkshopDir"
if ($LASTEXITCODE) { throw 'Mod build failed' }
dotnet publish Tools/Publisher -c Release -o artifacts/publisher
if ($LASTEXITCODE) { throw 'Publisher build failed' }
New-Item "$dest/1.6/Assemblies","$dest/1.7/Assemblies","$dest/1.7/Defs" -ItemType Directory -Force | Out-Null
Copy-Item Source/bin/Release/net48/VehicleTurretStabilizer.dll "$dest/1.6/Assemblies"
Copy-Item Source/bin/Release/net10.0/VehicleTurretStabilizer.dll "$dest/1.7/Assemblies"
Copy-Item About,Defs,Languages,LICENSE,LoadFolders.xml,Patches,Textures $dest -Recurse
# Only the in-game mod list needs a thumbnail. Steam uses Workshop/Preview.gif.
$preview = "$dest/About/Preview.png"
$source = [Drawing.Image]::FromFile((Resolve-Path About/Preview.png).Path)
try {
    if ($source.Width -gt 768) {
        $height = [int]($source.Height * 768 / $source.Width)
        $thumb = [Drawing.Bitmap]::new($source, 768, $height)
        try { $thumb.Save([IO.Path]::GetFullPath($preview, $PWD.Path), [Drawing.Imaging.ImageFormat]::Png) }
        finally { $thumb.Dispose() }
    }
} finally { $source.Dispose() }
Move-Item -LiteralPath "$dest/Defs/ShaderDefs" -Destination "$dest/1.7/Defs"
Copy-Item Shaders "$dest/1.7" -Recurse
Copy-Item Workshop artifacts -Recurse
Get-ChildItem $dest -Filter *.xml -Recurse | ForEach-Object { [void][xml](Get-Content $_ -Raw) }
if ((Get-Item Workshop/Preview.gif).Length -ge 1MB) { throw 'Preview too large' }
dotnet artifacts/publisher/Publisher.dll validate artifacts
if ($LASTEXITCODE) { throw 'Invalid Workshop payload' }
Compress-Archive $dest artifacts/VehiclePhysics.zip
if ($env:WORKSHOP_ID -match '^[1-9][0-9]+$') { Write-Host "Workshop item $env:WORKSHOP_ID" }
