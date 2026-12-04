param(
    [string]$Version = "1.0.0",
    [string]$OutputDir = "dist\release"
)

$ErrorActionPreference = "Stop"

# Prefer user-installed dotnet SDK if system dotnet has no SDKs
$dotnet = "dotnet"
if (Test-Path "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe") {
    $dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
    $env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$slnPath = Join-Path $repoRoot "AutoLuma.sln"
$csprojPath = Join-Path $repoRoot "src\AutoLuma\AutoLuma.csproj"
$outRoot = Join-Path $repoRoot $OutputDir
$standaloneDir = Join-Path $outRoot "stage-standalone"
$portableDir = Join-Path $outRoot "stage-portable"

if (Test-Path $outRoot) {
    Remove-Item $outRoot -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $standaloneDir, $portableDir | Out-Null

Write-Host "==> Running unit tests..."
& $dotnet test $slnPath -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

Write-Host "==> Publishing self-contained single-file executable (win-x64)..."
& $dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Version=$Version `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $standaloneDir `
    --nologo
if ($LASTEXITCODE -ne 0) { throw "Standalone publish failed." }

$standaloneName = "AutoLuma-v$Version-win-x64-standalone.exe"
$standaloneDest = Join-Path $outRoot $standaloneName
Copy-Item (Join-Path $standaloneDir "AutoLuma.exe") $standaloneDest -Force

Write-Host "==> Publishing framework-dependent portable package (win-x64)..."
& $dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $portableDir `
    --nologo
if ($LASTEXITCODE -ne 0) { throw "Portable publish failed." }

$portableZipName = "AutoLuma-v$Version-win-x64-portable.zip"
$portableZipDest = Join-Path $outRoot $portableZipName
Compress-Archive -Path (Join-Path $portableDir "*") -DestinationPath $portableZipDest -Force

# Clean staging folders
Remove-Item $standaloneDir, $portableDir -Recurse -Force

# Generate SHA256SUMS.txt
$checksumLines = @()
foreach ($file in @($standaloneDest, $portableZipDest)) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path $file -Leaf
    $checksumLines += "$hash  $name"
}
$checksumPath = Join-Path $outRoot "SHA256SUMS.txt"
Set-Content -Path $checksumPath -Value ($checksumLines -join "`n") -NoNewline

Write-Host "`n==> Release artifacts ready in $outRoot :"
Get-ChildItem $outRoot | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
Get-Content $checksumPath
