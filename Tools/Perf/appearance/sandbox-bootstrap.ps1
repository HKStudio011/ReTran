$ErrorActionPreference = 'Continue'
$evidence = 'C:\Evidence'
if (Test-Path (Join-Path $evidence 'enable-whatsnew-smoke')) {
    $env:RETRAN_WHATSNEW_SMOKE_CONTROL = Join-Path $evidence 'whatsnew-smoke-control.json'
}
$profileRoot = Join-Path $env:LOCALAPPDATA 'ReTran'
New-Item -ItemType Directory -Force $profileRoot | Out-Null
New-Item -ItemType Directory -Force (Join-Path $evidence 'core') | Out-Null
New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA 'ReTranTask16\WebView2') | Out-Null
Start-Transcript -Path (Join-Path $evidence 'bootstrap-transcript.log') -Force

$settings = @{
    provider = 'google'; src = 'auto'; dst = 'vi'; apiKey = $null
    overlayOnGame = $true; overlayCornerTicks = $true
    ocrDet = 'PP-OCRv6_small_det'; ocrRec = 'PP-OCRv6_small_rec'; ocrFps = 3; captureFps = 10
    floatingMenuOn = $false; floatingMenuCollapsed = $true
    llmMode = 'api'; llmBaseUrl = ''; llmApiModel = 'fixture'; llmActiveModel = ''
    appearanceGlass = 'off'; appearanceGlassStrength = 60; wallpaperAssetId = $null
    wallpaperFit = 'fill'; wallpaperOpacity = 25; wallpaperBlur = 8; wallpaperFade = $true
    appearanceRevision = 0
} | ConvertTo-Json -Depth 8
Set-Content -Path (Join-Path $profileRoot 'settings.json') -Value $settings -Encoding UTF8
$setup = @{
    flavor = 'cpu'; language = $null; steps = $null; tiers = $null; activeTier = $null; extraLangs = $null
    dets = @('PP-OCRv6_small_det'); activeDet = 'PP-OCRv6_small_det'
    recs = @('PP-OCRv6_small_rec'); activeRec = 'PP-OCRv6_small_rec'
    langs = @(); activeLang = $null; llmModels = @(); activeLlm = $null
    isComplete = $true; version = 1
} | ConvertTo-Json -Depth 8
Set-Content -Path (Join-Path $profileRoot 'setup.json') -Value $setup -Encoding UTF8

# WebView2 150+ ignores environment browser arguments for elevated hosts. This policy exists only in
# the disposable sandbox; the host registry and user profile are never touched.
New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments' -Force | Out-Null
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments' `
    -Name 'ReTran.App.exe' -Type String -Value '--remote-debugging-port=9223'
$webViewVersion = Get-ChildItem 'C:\WebView2' -Directory | Where-Object Name -Match '^\d+\.' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$env:DOTNET_ROOT = 'C:\dotnet'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:PATH = 'C:\dotnet;C:\node;' + $env:PATH
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $webViewVersion.FullName
$env:WEBVIEW2_USER_DATA_FOLDER = (Join-Path $env:LOCALAPPDATA 'ReTranTask16\WebView2')
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=9223'
$env:RETRAN_CORE_EXE = 'C:\Harness\appearancebench.exe'
$env:RETRAN_APPEARANCE_EVIDENCE = 'C:\Evidence\core'
$env:RETRAN_APPEARANCE_CONTROL = 'C:\Evidence\control.json'
$env:RETRAN_APPEARANCE_MEMORY_CONTROL = 'C:\Evidence\app-memory-control.json'
$env:RETRAN_APPEARANCE_CORE_MEMORY_CONTROL = 'C:\Evidence\core-memory-control.json'
$env:DOTNET_EnableWriteXorExecute = '0'
'{"shape":"wide","legacy":false,"empty":false}' | Set-Content (Join-Path $evidence 'control.json') -Encoding UTF8

# Deterministic real PNG inputs for the production importer/preprocessor. Files live only in Evidence.
Add-Type -AssemblyName System.Drawing
foreach ($kind in @('a','b')) {
    $bitmap = New-Object System.Drawing.Bitmap 1920,1080
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $colors = if ($kind -eq 'a') {
        @([System.Drawing.Color]::Firebrick,[System.Drawing.Color]::ForestGreen,[System.Drawing.Color]::RoyalBlue,[System.Drawing.Color]::Goldenrod)
    } else {
        @([System.Drawing.Color]::DarkViolet,[System.Drawing.Color]::DarkCyan,[System.Drawing.Color]::DarkOrange,[System.Drawing.Color]::SlateBlue)
    }
    for ($y=0; $y -lt 12; $y++) {
        for ($x=0; $x -lt 20; $x++) {
            $brush = New-Object System.Drawing.SolidBrush ($colors[($x+$y) % $colors.Count])
            $graphics.FillRectangle($brush,($x*96),($y*90),96,90)
            $brush.Dispose()
        }
    }
    $font = New-Object System.Drawing.Font -ArgumentList @('Arial',[single]54,[System.Drawing.FontStyle]::Bold)
    $textBrush = [System.Drawing.Brushes]::White
    $graphics.DrawString("RETRAN TASK16 $kind",$font,$textBrush,250,480)
    $bitmap.Save((Join-Path $evidence "wallpaper-$kind.png"),[System.Drawing.Imaging.ImageFormat]::Png)
    $font.Dispose(); $graphics.Dispose(); $bitmap.Dispose()
}

# High-entropy retention input: the raw HTTP client can pause after headers while the server still
# owns the response lease. This is a new fixture; wallpaper-a/b and their existing uses are unchanged.
$noiseBitmap = [System.Drawing.Bitmap]::new(1800,1800,[System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$noiseData = $noiseBitmap.LockBits(
    [System.Drawing.Rectangle]::new(0,0,1800,1800),
    [System.Drawing.Imaging.ImageLockMode]::WriteOnly,
    [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
try {
    $noiseBytes = New-Object byte[] ([Math]::Abs($noiseData.Stride) * 1800)
    [System.Random]::new(16016).NextBytes($noiseBytes)
    [System.Runtime.InteropServices.Marshal]::Copy($noiseBytes,0,$noiseData.Scan0,$noiseBytes.Length)
}
finally {
    $noiseBitmap.UnlockBits($noiseData)
}
$noiseBitmap.Save((Join-Path $evidence 'wallpaper-retention.png'),[System.Drawing.Imaging.ImageFormat]::Png)
$noiseBitmap.Dispose()
if (-not (Test-Path (Join-Path $evidence 'wallpaper-retention.png'))) {
    throw 'The retention wallpaper fixture was not created.'
}

$machine = [ordered]@{
    computer = $env:COMPUTERNAME; user = $env:USERNAME
    os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber)
    cpu = (Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors)
    dotnet = (& C:\dotnet\dotnet.exe --version 2>&1 | Out-String).Trim()
    node = (& C:\node\node.exe --version 2>&1 | Out-String).Trim()
    localAppData = $env:LOCALAPPDATA; appBase = 'C:\ReTranApp'; harnessBase = 'C:\Harness'
    webView2 = $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER
    settingsPath = (Join-Path $profileRoot 'settings.json'); setupPath = (Join-Path $profileRoot 'setup.json')
}
$machine | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $evidence 'environment.json') -Encoding UTF8

$app = Start-Process -FilePath 'C:\ReTranApp\ReTran.App.exe' -WorkingDirectory 'C:\ReTranApp' -PassThru `
    -RedirectStandardOutput (Join-Path $evidence 'app-stdout.log') -RedirectStandardError (Join-Path $evidence 'app-stderr.log')
$app.Id | Set-Content (Join-Path $evidence 'app.pid')
$obsWebSocketConfig = Join-Path $evidence 'obs-portable\config\obs-studio\plugin_config\obs-websocket'
New-Item -ItemType Directory -Force $obsWebSocketConfig | Out-Null
@{ alerts_enabled=$false; auth_required=$false; first_load=$false; server_enabled=$true;
    server_password=''; server_port=49320 } | ConvertTo-Json |
    Set-Content (Join-Path $obsWebSocketConfig 'config.json') -Encoding UTF8
$obsExe = Join-Path $evidence 'obs-portable\bin\64bit\obs64.exe'
$obs = Start-Process -FilePath $obsExe -WorkingDirectory (Split-Path $obsExe) -PassThru `
    -ArgumentList @('--portable','--multi','--disable-updater','--disable-shutdown-check',
        '--disable-missing-files-check','--profile','Task16','--websocket_port','49320',
        '--websocket_ipv4_only','--websocket_debug','--remote-debugging-port=9224') `
    -RedirectStandardOutput (Join-Path $evidence 'obs-stdout.log') -RedirectStandardError (Join-Path $evidence 'obs-stderr.log')
$obs.Id | Set-Content (Join-Path $evidence 'obs.pid')

$ready = $false
$deadline = [DateTime]::UtcNow.AddSeconds(180)
while ([DateTime]::UtcNow -lt $deadline -and -not $app.HasExited) {
    try {
        $version = Invoke-RestMethod -Uri 'http://127.0.0.1:9223/json/version' -TimeoutSec 2
        $targets = Invoke-RestMethod -Uri 'http://127.0.0.1:9223/json/list' -TimeoutSec 2
        $client = New-Object System.Net.Sockets.TcpClient
        $client.Connect('127.0.0.1',49320); $client.Dispose()
        $version | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $evidence 'cdp-version.json') -Encoding UTF8
        $targets | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $evidence 'cdp-targets.json') -Encoding UTF8
        $ready = $true; break
    } catch { Start-Sleep -Milliseconds 500 }
}
[ordered]@{ ready=$ready; appPid=$app.Id; obsPid=$obs.Id; appExited=$app.HasExited; obsExited=$obs.HasExited;
    time=[DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content (Join-Path $evidence 'ready.json') -Encoding UTF8

$lastRequest = ''
while (-not (Test-Path (Join-Path $evidence 'stop'))) {
    $requestPath = Join-Path $evidence 'request.json'
    if (Test-Path $requestPath) {
        try {
            $request = Get-Content $requestPath -Raw | ConvertFrom-Json
            if ($request.id -and $request.id -ne $lastRequest) {
                $lastRequest = [string]$request.id
                $output = Join-Path $evidence ("response-$lastRequest.log")
                $node = Start-Process -FilePath 'C:\node\node.exe' -ArgumentList 'C:\Task16\runtime-driver.mjs' `
                    -WorkingDirectory 'C:\Task16' -PassThru -RedirectStandardOutput $output `
                    -RedirectStandardError ($output + '.err')
                $completed = $node.WaitForExit(1200000)
                if (-not $completed) { $node.Kill(); $node.WaitForExit() }
                $resultPath = Join-Path $evidence "result-$lastRequest.json"
                $exit = $(if (-not $completed) { 124 } elseif (Test-Path $resultPath) {
                    $runResult = Get-Content $resultPath -Raw | ConvertFrom-Json
                    $(if ($runResult.ok) { 0 } else { 1 })
                } else { 1 })
                [ordered]@{ id=$lastRequest; exitCode=$exit; time=[DateTime]::UtcNow.ToString('o') } |
                    ConvertTo-Json | Set-Content (Join-Path $evidence "response-$lastRequest.json") -Encoding UTF8
            }
        } catch { $_ | Out-String | Set-Content (Join-Path $evidence 'request-error.log') -Encoding UTF8 }
    }
    Start-Sleep -Milliseconds 300
}
Copy-Item (Join-Path $profileRoot 'settings.json') (Join-Path $evidence 'settings-final.json') -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $profileRoot 'setup.json') (Join-Path $evidence 'setup-final.json') -Force -ErrorAction SilentlyContinue
Get-Process ReTran.App,appearancebench,obs64,obs-browser-page,msedgewebview2,chrome -ErrorAction SilentlyContinue |
    Select-Object Id,ProcessName,CPU,WorkingSet64,Path | ConvertTo-Json -Depth 4 |
    Set-Content (Join-Path $evidence 'processes-before-sandbox-shutdown.json') -Encoding UTF8
Stop-Transcript -ErrorAction SilentlyContinue
