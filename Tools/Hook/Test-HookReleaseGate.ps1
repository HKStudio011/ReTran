[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$releaseScript = Join-Path $PSScriptRoot '..\Release\Test-ReleasePackage.ps1'
$tempRoot = Join-Path $env:LOCALAPPDATA 'Temp\opencode\retran-release-gate-selfchecks'
$runRoot = Join-Path $tempRoot ([guid]::NewGuid().ToString('N'))

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw $Message
    }
}

function Write-PeDll([string]$Path, [uint16]$Machine) {
    $bytes = [byte[]]::new(128)
    $bytes[0] = 0x4D
    $bytes[1] = 0x5A
    [BitConverter]::GetBytes([int]0x40).CopyTo($bytes, 0x3C)
    $bytes[0x40] = 0x50
    $bytes[0x41] = 0x45
    [BitConverter]::GetBytes($Machine).CopyTo($bytes, 0x44)
    [BitConverter]::GetBytes([uint16]0x2000).CopyTo($bytes, 0x56)
    [IO.File]::WriteAllBytes($Path, $bytes)
}

try {
    $cases = @(
        @{ Name = 'missing'; Machine = $null; Expected = 'Core publish native hook DLL missing' },
        @{ Name = 'wrong-architecture'; Machine = [uint16]0x014C; Expected = 'Expected x64 PE machine 0x8664, got 0x014C' }
    )

    foreach ($case in $cases) {
        $caseRoot = Join-Path $runRoot $case.Name
        $output = Join-Path $caseRoot 'app'
        $core = Join-Path $caseRoot 'core'
        $appPayload = Join-Path $output 'wwwroot\app.txt'
        $project = Join-Path $caseRoot 'ReTran.App.csproj'
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $appPayload), (Join-Path $core 'Llm') | Out-Null
        [IO.File]::WriteAllText($appPayload, 'app payload must remain unchanged')
        [IO.File]::WriteAllText((Join-Path $core 'Llm\catalog.json'), '{}')
        foreach ($name in @('ReTran.Core.exe', 'ReTran.Core.dll', 'ReTran.Core.deps.json', 'ReTran.Core.runtimeconfig.json')) {
            [IO.File]::WriteAllText((Join-Path $core $name), 'fixture')
        }
        [IO.File]::WriteAllText($project, '<Project><PropertyGroup><Version>1.2.3.4</Version><ApplicationDisplayVersion>1.2.3</ApplicationDisplayVersion></PropertyGroup></Project>')

        if ($null -ne $case.Machine) {
            $nativeDirectory = Join-Path $core 'native'
            New-Item -ItemType Directory -Force -Path $nativeDirectory | Out-Null
            Write-PeDll -Path (Join-Path $nativeDirectory 'retran_hook.dll') -Machine $case.Machine
        }

        $beforeHash = (Get-FileHash -LiteralPath $appPayload -Algorithm SHA256).Hash
        $failure = $null
        try {
            & $releaseScript -OutputDir $output -CorePublishDir $core -ProjectPath $project
        }
        catch {
            $failure = $_
        }

        Assert-True ($null -ne $failure) "$($case.Name): release gate unexpectedly accepted the fixture."
        Assert-True ($failure.Exception.Message.Contains($case.Expected)) "$($case.Name): expected '$($case.Expected)', got '$($failure.Exception.Message)'."
        Assert-True ($beforeHash -eq (Get-FileHash -LiteralPath $appPayload -Algorithm SHA256).Hash) "$($case.Name): App payload hash changed."
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $output 'native\retran_hook.dll'))) "$($case.Name): invalid native DLL reached the App package."
        Write-Host "Self-check passed: $($case.Name) native hook rejected without changing App payload."
    }
}
finally {
    if (Test-Path -LiteralPath $runRoot) {
        Remove-Item -LiteralPath $runRoot -Recurse -Force
    }
}
