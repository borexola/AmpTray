<#
.SYNOPSIS
  Builds the self-contained app, a portable zip and the MSI installer into artifacts\out.

.EXAMPLE
  .\build\build.ps1                      # version from the csproj (0.0.1)
  .\build\build.ps1 -Version 0.2.0       # what CI runs for tag v0.2.0
  .\build\build.ps1 -SkipInstaller       # just publish + zip
#>
param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [switch]$SkipInstaller
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent   # repository root
$src = Join-Path $root "src\AmpTray"
$publish = Join-Path $root "artifacts\publish"
$out = Join-Path $root "artifacts\out"
$WixVersion = "5.0.2"

if (-not $Version) {
    $Version = ([xml](Get-Content "$src\AmpTray.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
# MSI/file versions must be numeric: drop any -prerelease suffix.
$numericVersion = ($Version -split '-')[0]

Remove-Item -Recurse -Force $publish, $out -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $out | Out-Null

if (-not (Test-Path "$src\Assets\app.ico")) { & "$PSScriptRoot\make-icon.ps1" }

Write-Host "== Publishing $Version (self-contained win-x64)"
dotnet publish "$src\AmpTray.csproj" -c $Configuration -r win-x64 -p:SelfContained=true `
    -p:Version=$Version -p:FileVersion=$numericVersion -p:PublishSingleFile=false -o $publish /nologo -v q
if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }
Get-ChildItem $publish -Filter *.pdb | Remove-Item -Force

# The in-game overlay window is a program of its own (it needs its own uiAccess manifest), compiled to machine code
# with no .NET runtime in it (NativeAOT: needs the Visual Studio C++ build tools, which GitHub's Windows runners have).
# Only its one exe goes into the app's folder.
Write-Host "== Publishing the overlay program (NativeAOT)"
$overlayPublish = Join-Path $root "artifacts\publish-overlay"
Remove-Item -Recurse -Force $overlayPublish -ErrorAction SilentlyContinue
dotnet publish "$root\src\AmpTray.Overlay\AmpTray.Overlay.csproj" -c $Configuration -r win-x64 `
    -p:Version=$Version -p:FileVersion=$numericVersion -o $overlayPublish /nologo -v q
if ($LASTEXITCODE) { throw "dotnet publish (overlay) failed ($LASTEXITCODE)" }
if (-not (Test-Path "$overlayPublish\AmpTray.Overlay.exe")) { throw "AmpTray.Overlay.exe was not built" }
# A managed build would come with a .dll beside the exe and would need the runtime: never ship that one.
if (Test-Path "$overlayPublish\AmpTray.Overlay.dll") { throw "The overlay program was not compiled with NativeAOT" }
Copy-Item "$overlayPublish\AmpTray.Overlay.exe" (Join-Path $publish "AmpTray.Overlay.exe") -Force

Write-Host "== PresentMon (Intel, MIT): frame counter used by the background service"
$pmVersion = "2.6.0"
$pmSha = "B2A706BC6AD475749E3B7E3409263AA1E6906D45BDCF993F6DBC0F660188F1AF"
$pmCache = Join-Path $root "artifacts\tools\PresentMon-$pmVersion-x64.exe"
if (-not (Test-Path $pmCache) -or (Get-FileHash $pmCache).Hash -ne $pmSha) {
    New-Item -ItemType Directory -Force (Split-Path $pmCache) | Out-Null
    Invoke-WebRequest -Uri "https://github.com/GameTechDev/PresentMon/releases/download/v$pmVersion/PresentMon-$pmVersion-x64.exe" -OutFile $pmCache -UseBasicParsing
    if ((Get-FileHash $pmCache).Hash -ne $pmSha) { Remove-Item $pmCache; throw "PresentMon download hash mismatch" }
}
Copy-Item $pmCache (Join-Path $publish "PresentMon.exe") -Force
Copy-Item (Join-Path $PSScriptRoot "PresentMon-LICENSE.txt") (Join-Path $publish "PresentMon-LICENSE.txt") -Force

Write-Host "== Portable zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = "$out\AmpTray-$Version-win-x64-portable.zip"
# Freshly published files are sometimes still being scanned by antivirus; retry briefly instead of failing.
for ($attempt = 1; ; $attempt++) {
    try {
        Remove-Item $zip -ErrorAction SilentlyContinue
        [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        break
    } catch {
        if ($attempt -ge 5) { throw }
        Write-Host "   zip attempt $attempt failed ($($_.Exception.Message.Trim())); retrying"
        Start-Sleep -Seconds 3
    }
}

if ($SkipInstaller) { return }

Write-Host "== MSI installer (WiX $WixVersion)"
$wix = Get-Command wix -ErrorAction SilentlyContinue
if (-not $wix) {
    $toolPath = Join-Path $root "artifacts\tools"
    if (-not (Test-Path "$toolPath\wix.exe")) {
        dotnet tool install wix --version $WixVersion --tool-path $toolPath | Out-Null
    }
    $wixExe = "$toolPath\wix.exe"
} else {
    $wixExe = $wix.Source
}
Push-Location $root
try {
    & $wixExe extension add "WixToolset.Util.wixext/$WixVersion" | Out-Null
    & $wixExe extension add "WixToolset.UI.wixext/$WixVersion" | Out-Null
    & $wixExe build "$PSScriptRoot\installer\Product.wxs" -arch x64 -ext WixToolset.Util.wixext -ext WixToolset.UI.wixext `
        -d "Version=$numericVersion" -d "PublishDir=$publish" -d "SourceDir=$root" `
        -pdbtype none -o "$out\AmpTray-$Version-x64.msi"
    if ($LASTEXITCODE) { throw "wix build failed ($LASTEXITCODE)" }
} finally {
    Pop-Location
}

Write-Host "== Done"
Get-ChildItem $out | Format-Table Name, @{ n = 'MB'; e = { [Math]::Round($_.Length / 1MB, 1) } } -AutoSize
