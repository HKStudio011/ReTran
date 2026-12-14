param(
    [Parameter(Mandatory=$true)][string]$Label,
    [Parameter(Mandatory=$true)][int]$DurationMs
)
$ErrorActionPreference = 'Continue'
$evidence = 'C:\Evidence'
$started = [DateTime]::UtcNow
$targets = Get-CimInstance Win32_Process | Where-Object {
    ($_.Name -eq 'ReTran.App.exe' -and $_.ExecutablePath -eq 'C:\ReTranApp\ReTran.App.exe') -or
    ($_.Name -eq 'appearancebench.exe' -and $_.ExecutablePath -eq 'C:\Harness\appearancebench.exe') -or
    ($_.Name -eq 'msedgewebview2.exe' -and $_.CommandLine -like '*ReTranTask16\WebView2*') -or
    ($_.Name -in @('obs64.exe','obs-browser-page.exe') -and $_.ExecutablePath -like 'C:\Evidence\obs-portable\*')
}
$targetInfo = @{}
foreach ($target in $targets) {
    $group = switch ($target.Name) {
        'ReTran.App.exe' { 'App' }
        'appearancebench.exe' { 'Core' }
        'msedgewebview2.exe' { 'WebView' }
        default { 'Obs' }
    }
    $targetInfo[[int]$target.ProcessId] = [pscustomobject]@{
        Name=$target.Name; Group=$group; CommandLine=$target.CommandLine; ExecutablePath=$target.ExecutablePath
    }
}
$samples = New-Object System.Collections.Generic.List[object]
$failures = New-Object System.Collections.Generic.List[object]
$deadline = [DateTime]::UtcNow.AddMilliseconds($DurationMs)
while ([DateTime]::UtcNow -lt $deadline) {
    $now = [DateTime]::UtcNow
    foreach ($id in @($targetInfo.Keys)) {
        try {
            $process = Get-Process -Id $id -ErrorAction Stop
            $samples.Add([pscustomobject]@{
                TimeUtc=$now.ToString('o'); Id=$id; Group=$targetInfo[$id].Group; Name=$targetInfo[$id].Name
                CPU=$process.CPU; WorkingSet64=$process.WorkingSet64; PrivateMemory64=$process.PrivateMemorySize64
            })
        } catch {
            $failures.Add([pscustomobject]@{ TimeUtc=$now.ToString('o'); Id=$id; Error=$_.Exception.Message })
        }
    }
    Start-Sleep -Milliseconds 250
}
$ended = [DateTime]::UtcNow
$durationSeconds = ($ended-$started).TotalSeconds
$processRows = foreach ($id in @($targetInfo.Keys)) {
    $rows = @($samples | Where-Object Id -eq $id | Sort-Object TimeUtc)
    if (@($rows).Count -gt 0) {
        $first=$rows[0]; $last=$rows[-1]
        [pscustomobject]@{
            Id=$id; Group=$first.Group; Name=$first.Name; Samples=$rows.Count
            CpuSeconds=($last.CPU-$first.CPU)
            CpuPercentOneCore=$(if($durationSeconds -gt 0){100*($last.CPU-$first.CPU)/$durationSeconds}else{$null})
            RssStart=$first.WorkingSet64; RssEnd=$last.WorkingSet64
            RssMax=($rows|Measure-Object WorkingSet64 -Maximum).Maximum
            PrivateStart=$first.PrivateMemory64; PrivateEnd=$last.PrivateMemory64
        }
    }
}
$groups = foreach ($group in @('App','Core','WebView','AppCore','Obs','Total')) {
    $rows = switch ($group) {
        'AppCore' { @($processRows | Where-Object Group -in @('App','Core','WebView')) }
        'Total' { @($processRows) }
        default { @($processRows | Where-Object Group -eq $group) }
    }
    if (@($rows).Count -gt 0) {
        [pscustomobject]@{
            Group=$group; Processes=@($rows).Count
            CpuSeconds=($rows|Measure-Object CpuSeconds -Sum).Sum
            CpuPercentOneCore=($rows|Measure-Object CpuPercentOneCore -Sum).Sum
            RssStart=($rows|Measure-Object RssStart -Sum).Sum; RssEnd=($rows|Measure-Object RssEnd -Sum).Sum
            RssMax=($rows|Measure-Object RssMax -Sum).Sum
            PrivateStart=($rows|Measure-Object PrivateStart -Sum).Sum
            PrivateEnd=($rows|Measure-Object PrivateEnd -Sum).Sum
        }
    }
}
[ordered]@{
    Label=$Label; StartedUtc=$started.ToString('o'); EndedUtc=$ended.ToString('o'); DurationSeconds=$durationSeconds
    LogicalProcessors=(Get-CimInstance Win32_Processor | Measure-Object NumberOfLogicalProcessors -Sum).Sum
    Targets=@($targetInfo.Values); Groups=@($groups); Processes=@($processRows); Samples=$samples
    FailedSamples=$failures
} | ConvertTo-Json -Depth 7 | Set-Content (Join-Path $evidence "perf-sample-$Label.json") -Encoding UTF8
