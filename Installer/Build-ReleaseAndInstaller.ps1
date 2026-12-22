[CmdletBinding()]
param(
    [switch]$SelfContained = $false,
    [switch]$SkipMsix = $false
)

$ErrorActionPreference = "Stop"

$installerDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $installerDir "..")
$appProject = Join-Path $repoRoot "BluetoothManager.App\BluetoothManager.App.csproj"
$distRoot = Join-Path $repoRoot "dist"
$publishDir = Join-Path $distRoot "Release\win-x64"
$msixStageDir = Join-Path $distRoot "msix-stage"
$msixOutPath = Join-Path $distRoot "BluetoothManager_1.0.0.0_x64.msix"

# Resolve .NET 10 SDK (check local install first if system PATH has older SDK)
$localDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
$dotnetExe = if (Test-Path $localDotnet) { $localDotnet } else { "dotnet" }

Write-Host "Using dotnet: $dotnetExe" -ForegroundColor Cyan
& $dotnetExe --version

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }

Write-Host "Publishing Release build (win-x64, SelfContained=$scFlag)..." -ForegroundColor Cyan
& $dotnetExe publish $appProject `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -p:PublishReadyToRun=true `
    -o $publishDir `
    -nologo

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Copy Assets folder alongside binaries for shortcuts/icons
$assetsSrc = Join-Path $repoRoot "BluetoothManager.App\Assets"
$assetsDst = Join-Path $publishDir "Assets"
New-Item -ItemType Directory -Force -Path $assetsDst | Out-Null
Copy-Item -Path (Join-Path $assetsSrc "*") -Destination $assetsDst -Force

Write-Host "Release build published to: $publishDir" -ForegroundColor Green

# Build MSIX Package using Windows SDK MakeAppx.exe
if (-not $SkipMsix) {
    $makeAppx = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1

    if ($null -eq $makeAppx) {
        Write-Warning "makeappx.exe not found in Windows Kits. Skipping MSIX generation."
    } else {
        if (Test-Path $msixStageDir) { Remove-Item $msixStageDir -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $msixStageDir | Out-Null

        Copy-Item -Path (Join-Path $publishDir "*") -Destination $msixStageDir -Recurse -Force
        Copy-Item -Path (Join-Path $installerDir "Package.appxmanifest") -Destination (Join-Path $msixStageDir "AppxManifest.xml") -Force

        if (Test-Path $msixOutPath) { Remove-Item $msixOutPath -Force }

        Write-Host "Packaging MSIX via $($makeAppx.FullName)..." -ForegroundColor Cyan
        & $makeAppx.FullName pack /d $msixStageDir /p $msixOutPath /o
        if ($LASTEXITCODE -ne 0) {
            throw "makeappx pack failed with exit code $LASTEXITCODE"
        }

        Remove-Item $msixStageDir -Recurse -Force
        Write-Host "MSIX package created: $msixOutPath" -ForegroundColor Green
        Write-Host "Note: Sign the MSIX with your organization code-signing certificate (signtool.exe) before enterprise sideloading, or use Installer\Install-BluetoothManager.cmd for direct per-user installation." -ForegroundColor Yellow
    }
}
