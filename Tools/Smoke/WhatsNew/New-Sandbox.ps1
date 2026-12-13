param(
    [Parameter(Mandatory=$true)][string]$AppDirectory,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $EvidenceDirectory | Out-Null
$escaped = {
    param([string]$Value)
    [System.Security.SecurityElement]::Escape((Resolve-Path $Value).Path)
}
$app = & $escaped $AppDirectory
$evidence = & $escaped $EvidenceDirectory
$scripts = & $escaped $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet'
$node = 'C:\Program Files\nodejs'
$webView = 'C:\Program Files (x86)\Microsoft\EdgeWebView\Application'
$wsb = Join-Path $EvidenceDirectory 'WhatsNewRuntimeSmoke.wsb'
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
    <MappedFolder><HostFolder>$app</HostFolder><SandboxFolder>C:\ReTranApp</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$dotnet</HostFolder><SandboxFolder>C:\dotnet</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$node</HostFolder><SandboxFolder>C:\node</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$webView</HostFolder><SandboxFolder>C:\WebView2</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$scripts</HostFolder><SandboxFolder>C:\Task20</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$evidence</HostFolder><SandboxFolder>C:\Evidence</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Task20\sandbox-bootstrap.ps1</Command></LogonCommand>
</Configuration>
"@
Set-Content -Path $wsb -Value $content -Encoding UTF8
Write-Output $wsb
