$ErrorActionPreference = 'Continue'
$evidence = 'C:\Evidence'
$env:DOTNET_ROOT = 'C:\dotnet'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:PATH = 'C:\dotnet;' + $env:PATH
$env:DOTNET_EnableWriteXorExecute = '0'
$lastRequest = ''
while (-not (Test-Path (Join-Path $evidence 'stop'))) {
    $requestPath = Join-Path $evidence 'request.json'
    if (Test-Path $requestPath) {
        try {
            $request = Get-Content $requestPath -Raw | ConvertFrom-Json
            if ($request.id -and $request.id -ne $lastRequest) {
                $lastRequest = [string]$request.id
                if ($request.action -eq 'shutdown') {
                    shutdown.exe /s /f /t 0
                    continue
                }
                if ($request.action -ne 'native-window') { throw "Unsupported native-only action $($request.action)" }
                $output = Join-Path $evidence ("response-$lastRequest.log")
                $mode = if ($request.mode) { [string]$request.mode } else { 'frosted' }
                $blur = if ($null -ne $request.blur) { [int]$request.blur } else { 8 }
                $process = Start-Process -FilePath 'C:\Harness\appearancebench.exe' `
                    -ArgumentList @('native-window', $mode, [string]$blur, $evidence) `
                    -WorkingDirectory 'C:\Harness' -PassThru `
                    -RedirectStandardOutput $output -RedirectStandardError ($output + '.err')
                $completed = $process.WaitForExit(240000)
                if (-not $completed) { $process.Kill(); $process.WaitForExit() }
                $resultPath = Join-Path $evidence "native-window-$mode-blur$blur-1920x1080.json"
                $exit = $(if (-not $completed) { 124 } elseif (Test-Path $resultPath) {
                    $runResult = Get-Content $resultPath -Raw | ConvertFrom-Json
                    $(if ($runResult.allPassed) { 0 } else { 2 })
                } else { 1 })
                [ordered]@{ id=$lastRequest; exitCode=$exit; time=[DateTime]::UtcNow.ToString('o') } |
                    ConvertTo-Json | Set-Content (Join-Path $evidence "response-$lastRequest.json") -Encoding UTF8
            }
        } catch {
            $_ | Out-String | Set-Content (Join-Path $evidence 'native-request-error.log') -Encoding UTF8
            if ($lastRequest) {
                [ordered]@{ id=$lastRequest; exitCode=1; time=[DateTime]::UtcNow.ToString('o') } |
                    ConvertTo-Json | Set-Content (Join-Path $evidence "response-$lastRequest.json") -Encoding UTF8
            }
        }
    }
    Start-Sleep -Milliseconds 300
}
