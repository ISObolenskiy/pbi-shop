param(
    [string]$InputPbix = "Shop.pbix",
    [string]$OutputPbix = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$inputPath = if ([IO.Path]::IsPathRooted($InputPbix)) { $InputPbix } else { Join-Path $repoRoot $InputPbix }

if (-not (Test-Path -LiteralPath $inputPath)) {
    throw "PBIX not found: $inputPath"
}

if ([string]::IsNullOrWhiteSpace($OutputPbix)) {
    $dir = Split-Path -Parent $inputPath
    $base = [IO.Path]::GetFileNameWithoutExtension($inputPath)
    $OutputPbix = Join-Path $dir "$base.orders-analysis-fixed.pbix"
}

$outputPath = if ([IO.Path]::IsPathRooted($OutputPbix)) { $OutputPbix } else { Join-Path $repoRoot $OutputPbix }
if ((Test-Path -LiteralPath $outputPath) -and -not $Force) {
    throw "Output already exists: $outputPath. Use -Force or choose another -OutputPbix."
}

$lockProbe = $null
try {
    $lockProbe = [IO.File]::Open($inputPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
}
catch {
    throw "PBIX is locked. Save and close it in Power BI Desktop first: $inputPath"
}
finally {
    if ($lockProbe) { $lockProbe.Dispose() }
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("shop_pbix_patch_" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempRoot | Out-Null

try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($inputPath, $tempRoot)

    $layoutPath = Join-Path $tempRoot "Report\Layout"
    if (-not (Test-Path -LiteralPath $layoutPath)) {
        throw "Report Layout not found inside PBIX."
    }

    $patcher = Join-Path $PSScriptRoot "patch_orders_analysis_layout.js"
    node $patcher $layoutPath
    if ($LASTEXITCODE -ne 0) {
        throw "Layout patch failed."
    }

    if (Test-Path -LiteralPath $outputPath) {
        Remove-Item -LiteralPath $outputPath -Force
    }

    [IO.Compression.ZipFile]::CreateFromDirectory($tempRoot, $outputPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "Created: $outputPath"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
