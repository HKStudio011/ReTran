param(
    [Parameter(Mandatory=$true)][string]$AppDirectory,
    [Parameter(Mandatory=$true)][string]$HarnessDirectory,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory,
    [string]$ObsDirectory = 'C:\Program Files\obs-studio'
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$scriptDirectory = $PSScriptRoot
New-Item -ItemType Directory -Force $EvidenceDirectory | Out-Null
$obsPortable = Join-Path $EvidenceDirectory 'obs-portable'
if (-not (Test-Path (Join-Path $obsPortable 'bin\64bit\obs64.exe'))) {
    & robocopy.exe $ObsDirectory $obsPortable /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "OBS portable copy failed with robocopy exit $LASTEXITCODE" }
}
# Windows Sandbox does not carry the host's VC++ redistributable registration. Use the host's existing
# runtime DLLs beside the portable OBS executables; no package or system-wide installation is needed.
foreach ($directory in @((Join-Path $obsPortable 'bin\64bit'), (Join-Path $obsPortable 'obs-plugins\64bit'))) {
    foreach ($name in @('vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_2.dll','concrt140.dll')) {
        Copy-Item (Join-Path 'C:\Windows\System32' $name) (Join-Path $directory $name) -Force
    }
}
$wsb = Join-Path $EvidenceDirectory 'AppearanceTask16.wsb'
$escaped = {
    param([string]$Value)
    [System.Security.SecurityElement]::Escape((Resolve-Path $Value).Path)
}
$app = & $escaped $AppDirectory
$harness = & $escaped $HarnessDirectory
$evidence = & $escaped $EvidenceDirectory
$scripts = & $escaped $scriptDirectory
$dotnet = 'C:\Program Files\dotnet'
$node = 'C:\Program Files\nodejs'
$webView = 'C:\Program Files (x86)\Microsoft\EdgeWebView\Application'
$chrome = 'C:\Program Files\Google\Chrome\Application'
$content = @"
<Configuration>
  <VGpu>Enable</VGpu>
  <Networking>Disable</Networking>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MemoryInMB>8192</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$app</HostFolder><SandboxFolder>C:\ReTranApp</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$harness</HostFolder><SandboxFolder>C:\Harness</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$dotnet</HostFolder><SandboxFolder>C:\dotnet</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$node</HostFolder><SandboxFolder>C:\node</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$webView</HostFolder><SandboxFolder>C:\WebView2</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$chrome</HostFolder><SandboxFolder>C:\Chrome</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$scripts</HostFolder><SandboxFolder>C:\Task16</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$evidence</HostFolder><SandboxFolder>C:\Evidence</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Task16\sandbox-bootstrap.ps1</Command></LogonCommand>
</Configuration>
"@
Set-Content -Path $wsb -Value $content -Encoding UTF8
Write-Output $wsb
