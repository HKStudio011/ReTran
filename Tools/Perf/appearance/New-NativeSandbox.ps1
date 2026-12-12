param(
    [Parameter(Mandatory=$true)][string]$HarnessDirectory,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory
)
$ErrorActionPreference = 'Stop'
$scriptDirectory = $PSScriptRoot
New-Item -ItemType Directory -Force $EvidenceDirectory | Out-Null
$wsb = Join-Path $EvidenceDirectory 'AppearanceTask16Native.wsb'
$escaped = {
    param([string]$Value)
    [System.Security.SecurityElement]::Escape((Resolve-Path $Value).Path)
}
$harness = & $escaped $HarnessDirectory
$evidence = & $escaped $EvidenceDirectory
$scripts = & $escaped $scriptDirectory
$dotnet = 'C:\Program Files\dotnet'
$content = @"
<Configuration>
  <VGpu>Enable</VGpu>
  <Networking>Disable</Networking>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$harness</HostFolder><SandboxFolder>C:\Harness</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$dotnet</HostFolder><SandboxFolder>C:\dotnet</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$scripts</HostFolder><SandboxFolder>C:\Task16</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$evidence</HostFolder><SandboxFolder>C:\Evidence</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Task16\native-window-bootstrap.ps1</Command></LogonCommand>
</Configuration>
"@
Set-Content -Path $wsb -Value $content -Encoding UTF8
Write-Output $wsb
