param(
    [Parameter(Mandatory = $true)][string]$ZipPath,
    [Parameter(Mandatory = $true)][string]$TargetDir,
    [Parameter(Mandatory = $true)][string]$ExeName
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $ZipPath)) {
    throw "Archive not found: $ZipPath"
}

$stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("zoon_extract_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

try {
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $stageDir -Force

    $exeFile = Get-ChildItem -LiteralPath $stageDir -Recurse -File -Filter $ExeName | Select-Object -First 1
    if (-not $exeFile) {
        throw "Executable '$ExeName' not found inside archive."
    }

    $sourceRoot = $exeFile.Directory.FullName

    # Move extracted files into TargetDir so exe sits directly at TargetDir\ExeName
    Get-ChildItem -LiteralPath $sourceRoot -Force | ForEach-Object {
        $dest = Join-Path $TargetDir $_.Name
        if (Test-Path -LiteralPath $dest) {
            Remove-Item -LiteralPath $dest -Recurse -Force
        }
        Move-Item -LiteralPath $_.FullName -Destination $dest -Force
    }
}
finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
