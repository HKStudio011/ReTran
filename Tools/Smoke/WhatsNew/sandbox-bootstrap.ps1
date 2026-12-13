$ErrorActionPreference = 'Continue'
$evidence = 'C:\Evidence'
New-Item -ItemType Directory -Force $evidence | Out-Null
Start-Transcript -Path (Join-Path $evidence 'bootstrap-transcript.log') -Force

# WebView2 150+ ignores environment browser arguments for elevated hosts. This policy exists only in
# the disposable sandbox; the host registry and user profile are never touched.
New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments' -Force | Out-Null
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments' `
    -Name 'ReTran.App.exe' -Type String -Value '--remote-debugging-port=9223 --disable-background-networking --no-first-run'
$webViewVersion = Get-ChildItem 'C:\WebView2' -Directory | Where-Object Name -Match '^\d+\.' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$env:DOTNET_ROOT = 'C:\dotnet'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:PATH = 'C:\dotnet;C:\node;' + $env:PATH
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $webViewVersion.FullName
$env:DOTNET_EnableWriteXorExecute = '0'

$machine = [ordered]@{
    computer = $env:COMPUTERNAME
    user = $env:USERNAME
    os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber)
    dotnet = (& C:\dotnet\dotnet.exe --version 2>&1 | Out-String).Trim()
    node = (& C:\node\node.exe --version 2>&1 | Out-String).Trim()
    webView2 = $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER
    networking = 'Disabled by WhatsNewRuntimeSmoke.wsb'
}
$machine | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $evidence 'environment.json') -Encoding UTF8

& C:\node\node.exe C:\Task20\runtime-driver.mjs *> (Join-Path $evidence 'driver-console.log')
$driverExit = $LASTEXITCODE
[ordered]@{
    driverExit = $driverExit
    completedUtc = [DateTime]::UtcNow.ToString('o')
    resultExists = Test-Path (Join-Path $evidence 'runtime-result.json')
} | ConvertTo-Json | Set-Content (Join-Path $evidence 'done.json') -Encoding UTF8

Get-CimInstance Win32_Process -Filter "Name='ReTran.App.exe' OR Name='ReTran.Core.exe' OR Name='msedgewebview2.exe'" |
    Select-Object ProcessId,ParentProcessId,Name,CommandLine | ConvertTo-Json -Depth 4 |
    Set-Content (Join-Path $evidence 'processes-after-driver.json') -Encoding UTF8
Stop-Transcript -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
shutdown.exe /s /f /t 0
