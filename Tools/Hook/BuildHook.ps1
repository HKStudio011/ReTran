[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$manifest = Join-Path $repoRoot 'ReTran.OCR\hook\Cargo.toml'
$output = Join-Path $repoRoot 'ReTran.OCR\hook\target\release\retran_hook.dll'
$nativeDirectory = Join-Path $repoRoot 'ReTran.Core\native'
$staged = Join-Path $nativeDirectory 'retran_hook.dll'

function Assert-X64PeDll([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "Not an MZ image: $Path"
    }
    $peOffset = [System.BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or $peOffset + 24 -gt $bytes.Length) {
        throw "Invalid PE header offset: $Path"
    }
    if ($bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or
        $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        throw "Invalid PE signature: $Path"
    }
    $machine = [System.BitConverter]::ToUInt16($bytes, $peOffset + 4)
    $characteristics = [System.BitConverter]::ToUInt16($bytes, $peOffset + 22)
    if ($machine -ne 0x8664) {
        throw "Expected x64 PE machine 0x8664, got 0x{0:X4}: $Path" -f $machine
    }
    if (($characteristics -band 0x2000) -eq 0) {
        throw "PE image is not a DLL: $Path"
    }
}

& cargo build --release --locked --manifest-path $manifest
if ($LASTEXITCODE -ne 0) {
    throw "Cargo release build failed with exit code $LASTEXITCODE."
}
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) {
    throw "Cargo did not produce $output"
}
Assert-X64PeDll $output
New-Item -ItemType Directory -Force -Path $nativeDirectory | Out-Null
Copy-Item -LiteralPath $output -Destination $staged -Force
Assert-X64PeDll $staged
if ((Get-FileHash -Algorithm SHA256 $output).Hash -ne (Get-FileHash -Algorithm SHA256 $staged).Hash) {
    throw "Staged DLL hash differs from Cargo output."
}
Write-Host "Staged x64 hook DLL: $staged"
