param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$ProjectRoot = $PSScriptRoot
$ProjectFile = Join-Path $ProjectRoot "wican-j2534-configurator.csproj"
$Dist = Join-Path $ProjectRoot "dist"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET SDK was not found. Install the .NET 9 SDK and retry."
}

Write-Host "Publishing WiCAN J2534 Configurator (framework-dependent single-file)..."
dotnet publish $ProjectFile -c $Configuration -r win-x64 --self-contained false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$PublishDir = Join-Path $ProjectRoot "bin\$Configuration\net9.0-windows10.0.19041.0\win-x64\publish"
$Exe = Join-Path $PublishDir "wican-j2534-configurator.exe"
if (-not (Test-Path $Exe)) {
    throw "Published executable not found at $Exe"
}

$winRtFiles = @(
    "wican-j2534-configurator.exe",
    "Microsoft.Windows.SDK.NET.dll",
    "WinRT.Runtime.dll"
)

New-Item -ItemType Directory -Force -Path $Dist | Out-Null
Get-ChildItem $Dist -Force | Remove-Item -Force -Recurse
foreach ($name in $winRtFiles) {
    $src = Join-Path $PublishDir $name
    if (-not (Test-Path $src)) {
        throw "Expected publish output missing: $src"
    }
    Copy-Item -Force $src (Join-Path $Dist $name)
}

Write-Host "Built $(Join-Path $Dist 'wican-j2534-configurator.exe') with WinRT projection DLLs beside it."
