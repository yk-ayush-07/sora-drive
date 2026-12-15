param(
    [switch]$SelfContained = $false,
    [string]$SignCertPath = "",
    [string]$SignCertPassword = "",
    [string]$SignCertThumbprint = "",
    [string]$TimestampUrl = "https://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:LocalAppData\Microsoft\dotnet;$env:PATH"

function Invoke-CodeSign {
    param([string]$TargetFile)
    if ([string]::IsNullOrWhiteSpace($SignCertPath) -and [string]::IsNullOrWhiteSpace($SignCertThumbprint)) {
        return
    }

    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $signtool) {
        $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    }
    if (-not $signtool) {
        throw "signtool.exe not found. Install Windows SDK Signing Tools or omit signing parameters for unsigned open-source builds."
    }

    $args = @("sign", "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($SignCertPath)) {
        $args += @("/f", $SignCertPath)
        if (-not [string]::IsNullOrWhiteSpace($SignCertPassword)) {
            $args += @("/p", $SignCertPassword)
        }
    } else {
        $args += @("/sha1", $SignCertThumbprint)
    }
    $args += $TargetFile

    Write-Host "Signing $TargetFile..."
    & $signtool @args
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed with exit code $LASTEXITCODE"
    }
}

$publishOut = Join-Path $repoRoot "dist\SoraDrive-win-x64"
if (Test-Path $publishOut) {
    Remove-Item $publishOut -Recurse -Force
}

Write-Host "Publishing SoraDrive.UI (Release win-x64, SelfContained=$SelfContained)..."
dotnet publish (Join-Path $repoRoot "src\SoraDrive.UI\SoraDrive.UI.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained:$SelfContained `
    -o $publishOut

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Rust sidecar (opt-in via UseRustEngine): build when cargo is available and
# copy sora-engine.exe into the publish dir so ZIP + installer include it.
# Absence is not fatal — the .NET engine remains fully functional.
$rustEngineSrc = Join-Path $repoRoot "rust\target\release\sora-engine.exe"
if (Get-Command cargo -ErrorAction SilentlyContinue) {
    Write-Host "Building Rust engine (cargo build --release)..."
    & cargo build --manifest-path (Join-Path $repoRoot "rust\sora-engine\Cargo.toml") --release
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed with exit code $LASTEXITCODE"
    }
} else {
    Write-Warning "cargo not found on PATH; skipping Rust engine build (sora-engine.exe will be absent from this package)."
}
if (Test-Path $rustEngineSrc) {
    Copy-Item $rustEngineSrc (Join-Path $publishOut "sora-engine.exe") -Force
    Write-Host "Copied Rust engine to $publishOut\sora-engine.exe"
    Invoke-CodeSign -TargetFile (Join-Path $publishOut "sora-engine.exe")
} else {
    Write-Warning "rust\target\release\sora-engine.exe not present; packaging without the Rust sidecar."
}

Invoke-CodeSign -TargetFile (Join-Path $publishOut "SoraDrive.UI.exe")

$zipPath = Join-Path $repoRoot "dist\SoraDrive-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$publishOut\*" -DestinationPath $zipPath
Write-Host "Created portable package: $zipPath"

$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LocalAppData\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    Write-Host "Compiling Windows installer with Inno Setup ($iscc)..."
    & $iscc (Join-Path $repoRoot "installer\SoraDrive.iss")
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    $setupExe = Join-Path $repoRoot "dist\SoraDriveSetup-1.0.0.exe"
    if (Test-Path $setupExe) {
        Invoke-CodeSign -TargetFile $setupExe
    }
} else {
    Write-Host "Inno Setup (ISCC.exe) not installed. Portable build is ready at $publishOut (compile installer\SoraDrive.iss anytime with Inno Setup 6)."
}
