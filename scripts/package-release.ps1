param(
    [ValidateSet("win-x64", "win-arm64", "linux-x64", "osx-arm64")]
    [string]$Rid = "win-x64"
)

$ErrorActionPreference = "Stop"
$RootDir = Split-Path -Parent $PSScriptRoot
$OutDir = Join-Path $RootDir "artifacts\release\zoon-$Rid"

Write-Host "[zoon-release] Publishing Zoon IDE (.NET 10) for $Rid..."
if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "toolchains\$Rid") | Out-Null

dotnet publish (Join-Path $RootDir "src\Zoon.App\Zoon.App.csproj") `
    -c Release `
    -r $Rid `
    --self-contained true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $OutDir

$UserToolchains = Join-Path $env:APPDATA "Zoon\toolchains\$Rid"
if (Test-Path $UserToolchains) {
    Write-Host "[zoon-release] Bundling portable compilers from $UserToolchains..."
    Copy-Item -Recurse -Force "$UserToolchains\*" (Join-Path $OutDir "toolchains\$Rid")
}

Write-Host "[zoon-release] Package ready at: $OutDir"
