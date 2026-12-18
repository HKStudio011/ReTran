[CmdletBinding()]
param(
    [ValidateSet('Windowed')]
    [string]$Mode = 'Windowed',
    [ValidateRange(60, 60)]
    [int]$Seconds = 60,
    [ValidateRange(600, 10000)]
    [int]$BaselineFrames = 1200,
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$evidenceRoot = Join-Path $env:LOCALAPPDATA 'Temp\opencode\retran-hook'

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Get-Percentile([double[]]$Values, [double]$Percentile) {
    if ($Values.Count -eq 0) { throw 'Percentile requires at least one sample.' }
    $sorted = @($Values | Sort-Object)
    $rank = [Math]::Max(1, [Math]::Ceiling($Percentile * $sorted.Count))
    return $sorted[[int]$rank - 1]
}

function Test-BudgetBreach([double]$CapturePercent, [double]$TotalPercent) {
    return $CapturePercent -ge 2.0 -or $TotalPercent -ge 8.0
}

if ($SelfTest) {
    Assert-True ((Get-Percentile @(4, 1, 3, 2) 0.50) -eq 2) 'Nearest-rank p50 self-check failed.'
    Assert-True ((Get-Percentile @(4, 1, 3, 2) 0.95) -eq 4) 'Nearest-rank p95 self-check failed.'
    Assert-True (Test-BudgetBreach 2.0 0.0) 'Capture threshold must be inclusive.'
    Assert-True (Test-BudgetBreach 0.0 8.0) 'Total threshold must be inclusive.'
    Assert-True (-not (Test-BudgetBreach 1.99 7.99)) 'Below-threshold self-check failed.'
    $emptyFailed = $false
    try { Get-Percentile @() 0.50 | Out-Null } catch { $emptyFailed = $true }
    Assert-True $emptyFailed 'Empty percentile input must fail.'
    Write-Host 'PASS: Measure-Hook deterministic self-checks'
    exit 0
}

if (-not $IsWindows) { throw 'Measure-Hook requires Windows and the repository D3D11 fixture.' }

$runDirectory = Join-Path $evidenceRoot ("perf-{0}-{1:yyyyMMdd-HHmmss}-{2}" -f $Mode.ToLowerInvariant(), [DateTimeOffset]::UtcNow, [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $runDirectory | Out-Null
$summaryPath = Join-Path $runDirectory 'summary.json'
$assertions = [Collections.Generic.List[object]]::new()
$script:activeHarness = $null
$script:activeFixture = $null
$script:gpuJob = $null

function Assert-Measurement([string]$Name, [bool]$Condition, $Details) {
    $assertions.Add([ordered]@{
        name = $Name
        status = $(if ($Condition) { 'pass' } else { 'fail' })
        details = $Details
    })
    if (-not $Condition) { throw "Measurement assertion failed: $Name" }
}

function Wait-File([string]$Path, [int]$TimeoutSeconds, [scriptblock]$Diagnostics) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while (-not [IO.File]::Exists($Path)) {
        if ([DateTimeOffset]::UtcNow -ge $deadline) {
            throw "Timed out waiting for $Path. $(& $Diagnostics)"
        }
        Start-Sleep -Milliseconds 50
    }
}

function Start-Fixture([string]$Role, [int]$Frames) {
    $fixtureExe = Join-Path $repoRoot 'ReTran.OCR\hook\target\release\d3d11_fixture.exe'
    $reportPath = Join-Path $runDirectory "$Role-fixture-report.json"
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $fixtureExe
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('--mode', $Mode.ToLowerInvariant(), '--present', 'present', '--format', 'bgra8',
            '--frames', $Frames.ToString(), '--width', '640', '--height', '360', '--report', $reportPath)) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    Assert-True $process.Start() "Could not start $Role repository fixture."
    $readyLine = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult()
    Assert-True ($null -ne $readyLine -and $readyLine.StartsWith('FIXTURE_READY ', [StringComparison]::Ordinal)) "$Role fixture did not report FIXTURE_READY."
    $ready = $readyLine.Substring('FIXTURE_READY '.Length) | ConvertFrom-Json
    return [pscustomobject]@{
        Role = $Role
        Process = $process
        Ready = $ready
        ReportPath = $reportPath
        StdoutTask = $process.StandardOutput.ReadToEndAsync()
        StderrTask = $process.StandardError.ReadToEndAsync()
    }
}

function Stop-Fixture($Fixture) {
    if ($null -eq $Fixture) { return $null }
    $cleanup = 'already-exited'
    if (-not $Fixture.Process.HasExited) {
        $cleanup = 'CloseMainWindow'
        $Fixture.Process.CloseMainWindow() | Out-Null
        if (-not $Fixture.Process.WaitForExit(5000)) {
            $cleanup = 'Kill(entireProcessTree) after CloseMainWindow timeout'
            $Fixture.Process.Kill($true)
        }
    }
    $Fixture.Process.WaitForExit()
    return [ordered]@{
        pid = $Fixture.Process.Id
        exit_code = $Fixture.Process.ExitCode
        cleanup = $cleanup
        stdout_tail = $Fixture.StdoutTask.GetAwaiter().GetResult()
        stderr = $Fixture.StderrTask.GetAwaiter().GetResult()
        report_path = $Fixture.ReportPath
    }
}

$harnessSource = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;

public static class Program
{
    public static int Main(string[] args)
    {
        string directory = args[2];
        try { return RunAsync(args, directory).GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(directory, "harness-error.json"), JsonSerializer.Serialize(new { error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args, string directory)
    {
        int pid = int.Parse(args[0]);
        nint hwnd = (nint)Convert.ToInt64(args[1], 16);
        long frames = 0, bytes = 0, validationErrors = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HookSessionManager();
        JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
        {
            ["processId"] = pid,
            ["hwnd"] = $"0x{hwnd:X16}"
        }, CancellationToken.None))!;
        ICaptureSource source = await manager.PrepareSourceAsync(new HookTarget(pid, hwnd),
            Guid.Parse(authorized["permit"]!.GetValue<string>()), CancellationToken.None);
        using (source)
        {
            source.FrameArrived += (_, e) =>
            {
                try
                {
                    if (e.Frame.Pixels.Length != checked(e.Frame.Width * e.Frame.Height * 4))
                        Interlocked.Increment(ref validationErrors);
                    Interlocked.Add(ref bytes, e.Frame.Pixels.LongLength);
                    Interlocked.Increment(ref frames);
                    first.TrySetResult();
                }
                finally { e.Frame.Dispose(); }
            };
            source.Start();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(25));
            File.WriteAllText(Path.Combine(directory, "harness-ready.json"), JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                core_assembly = typeof(HookSessionManager).Assembly.Location,
                capture_source = source.GetType().FullName,
                capture_fps = 10,
                sidecar_started = false,
                app_started = false
            }, new JsonSerializerOptions { WriteIndented = true }));

            string startPath = Path.Combine(directory, "measurement.start");
            string stopPath = Path.Combine(directory, "measurement.stop");
            while (!File.Exists(startPath)) await Task.Delay(25);
            Interlocked.Exchange(ref frames, 0);
            Interlocked.Exchange(ref bytes, 0);
            var elapsed = Stopwatch.StartNew();
            File.WriteAllText(Path.Combine(directory, "harness-measurement-started.json"),
                JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, pid = Environment.ProcessId }));
            while (!File.Exists(stopPath))
            {
                if (Process.GetProcessById(pid).HasExited) throw new InvalidOperationException("Fixture exited during measurement.");
                if (elapsed.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("Controller did not stop the measurement harness.");
                await Task.Delay(50);
            }
            File.WriteAllText(Path.Combine(directory, "harness-final.json"), JsonSerializer.Serialize(new
            {
                frames = Interlocked.Read(ref frames),
                payload_bytes = Interlocked.Read(ref bytes),
                validation_errors = Interlocked.Read(ref validationErrors),
                elapsed_seconds = elapsed.Elapsed.TotalSeconds,
                source_running = source.IsRunning
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        return 0;
    }
}
'@

$samplerSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

public static class ControlSampler
{
    private const int ControlBytes = 256;
    [DllImport("kernel32.dll")] private static extern bool QueryPerformanceFrequency(out long value);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    private sealed class Control
    {
        public ulong Generation, FrameGeneration, Latest, Drops, Detours, Readbacks, MappingBytes;
        public uint Width, Height, Fps, BackendApi, BackendState, Terminal;
        public long LastDuration, LastReadback;
        public byte[] Nonce = new byte[16];
    }

    public static void Run(int fixturePid, int corePid, string directory, int seconds)
    {
        Directory.CreateDirectory(directory);
        using var fixture = Process.GetProcessById(fixturePid);
        using var core = Process.GetProcessById(corePid);
        using var mapping = MemoryMappedFile.OpenExisting($@"Local\ReTran.Hook.Control.V1.{fixturePid}", MemoryMappedFileRights.Read);
        using var control = mapping.CreateViewAccessor(0, ControlBytes, MemoryMappedFileAccess.Read);
        QueryPerformanceFrequency(out long qpcFrequency);
        Control initial = ReadControl(control, fixturePid);
        if (initial.FrameGeneration == 0 || initial.MappingBytes == 0) throw new InvalidDataException("Frame mapping is not ready.");
        string frameName = $@"Local\ReTran.Hook.Frames.V1.{fixturePid}.{initial.Generation}.{initial.FrameGeneration}";
        using var frameMapping = MemoryMappedFile.OpenExisting(frameName, MemoryMappedFileRights.Read);
        using var frame = frameMapping.CreateViewAccessor(0, checked((long)initial.MappingBytes), MemoryMappedFileAccess.Read);
        JsonObject frameEvidence = ValidateFrameMap(frame, initial);
        var processSamples = new JsonArray { ProcessJson(0, fixture, core) };

        var detourSamples = new JsonArray();
        var readbackSamples = new JsonArray();
        var snapshots = new JsonArray();
        ulong lastDetour = initial.Detours;
        ulong lastSampledCompletedDetour = initial.Detours;
        ulong detourMissed = 0, readbackMissed = 0, readbackPairErrors = 0;
        ulong pendingReadback = 0, lastReadback = initial.Readbacks;
        int detourCount = 0, readbackCount = 0;
        double nextSnapshot = 0;
        var watch = Stopwatch.StartNew();
        timeBeginPeriod(1);
        try
        {
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                Control current = ReadControl(control, fixturePid);
                double elapsed = watch.Elapsed.TotalSeconds;

                if (current.Detours != lastDetour)
                {
                    if (current.Detours < lastDetour) throw new InvalidDataException("Detour counter regressed.");
                    ulong completedThrough = current.Detours - 1;
                    if (completedThrough > initial.Detours)
                    {
                        detourMissed += completedThrough - lastSampledCompletedDetour - 1;
                        detourSamples.Add(new JsonObject
                        {
                            ["call"] = completedThrough,
                            ["duration_qpc"] = current.LastDuration,
                            ["duration_ms"] = current.LastDuration * 1000.0 / qpcFrequency
                        });
                        detourCount++;
                        lastSampledCompletedDetour = completedThrough;
                    }
                    lastDetour = current.Detours;
                }

                if (pendingReadback != 0)
                {
                    if (current.Readbacks == pendingReadback)
                    {
                        AddReadback(frame, current, qpcFrequency, readbackSamples, ref readbackPairErrors);
                        readbackCount++;
                        lastReadback = pendingReadback;
                        pendingReadback = 0;
                    }
                    else if (current.Readbacks > pendingReadback)
                    {
                        readbackMissed += current.Readbacks - pendingReadback;
                        pendingReadback = current.Readbacks;
                    }
                }
                if (pendingReadback == 0 && current.Readbacks > lastReadback)
                {
                    readbackMissed += current.Readbacks - lastReadback - 1;
                    pendingReadback = current.Readbacks;
                }

                if (elapsed >= nextSnapshot)
                {
                    snapshots.Add(ControlJson(elapsed, current));
                    nextSnapshot = elapsed + 1.0;
                }
                Thread.Sleep(1);
            }

            Control final = ReadControl(control, fixturePid);
            if (pendingReadback != 0 && final.Readbacks == pendingReadback)
            {
                AddReadback(frame, final, qpcFrequency, readbackSamples, ref readbackPairErrors);
                readbackCount++;
                lastReadback = pendingReadback;
                pendingReadback = 0;
            }
            if (pendingReadback != 0) readbackMissed++;
            else if (final.Readbacks > lastReadback) readbackMissed += final.Readbacks - lastReadback;
            processSamples.Add(ProcessJson(watch.Elapsed.TotalSeconds, fixture, core));
            snapshots.Add(ControlJson(watch.Elapsed.TotalSeconds, final));

            ulong eligibleDetours = lastDetour > initial.Detours ? lastDetour - initial.Detours - 1 : 0;
            var result = new JsonObject
            {
                ["elapsed_seconds"] = watch.Elapsed.TotalSeconds,
                ["qpc_frequency"] = qpcFrequency,
                ["initial_control"] = ControlJson(0, initial),
                ["final_control"] = ControlJson(watch.Elapsed.TotalSeconds, final),
                ["detour_sample_count"] = detourCount,
                ["detour_eligible_count"] = eligibleDetours,
                ["detour_missed_count"] = detourMissed,
                ["readback_sample_count"] = readbackCount,
                ["readback_missed_count"] = readbackMissed,
                ["readback_pair_errors"] = readbackPairErrors,
                ["frame_mapping"] = frameEvidence
            };
            WriteJson(Path.Combine(directory, "sampler-result.json"), result);
            WriteJson(Path.Combine(directory, "detour-timings.json"), new JsonObject { ["samples"] = detourSamples });
            WriteJson(Path.Combine(directory, "readback-timings.json"), new JsonObject { ["samples"] = readbackSamples });
            WriteJson(Path.Combine(directory, "control-snapshots.json"), new JsonObject { ["samples"] = snapshots });
            WriteJson(Path.Combine(directory, "process-samples.json"), new JsonObject { ["samples"] = processSamples });
        }
        finally { timeEndPeriod(1); }
    }

    private static void AddReadback(MemoryMappedViewAccessor frame, Control control, long frequency,
        JsonArray samples, ref ulong errors)
    {
        // Observe slot metadata without changing slot state or retaining pixels.
        ulong slotStride = frame.ReadUInt64(64);
        bool found = false;
        for (int slot = 0; slot < 3; slot++)
        {
            long offset = checked(128L + (long)slotStride * slot);
            if (frame.ReadUInt64(offset) != control.Latest) continue;
            long submitted = frame.ReadInt64(offset + 32);
            double latency = (control.LastReadback - submitted) * 1000.0 / frequency;
            if (submitted < 0 || latency < 0) { errors++; return; }
            samples.Add(new JsonObject
            {
                ["readback"] = control.Readbacks,
                ["sequence"] = control.Latest,
                ["submitted_qpc"] = submitted,
                ["completed_qpc"] = control.LastReadback,
                ["latency_ms"] = latency
            });
            found = true;
            break;
        }
        if (!found) errors++;
    }

    private static Control ReadControl(MemoryMappedViewAccessor view, int pid)
    {
        byte[] b = new byte[ControlBytes];
        if (view.ReadArray(0, b, 0, b.Length) != b.Length) throw new InvalidDataException("Short control read.");
        Thread.MemoryBarrier();
        if (Encoding.ASCII.GetString(b, 0, 8) != "RTHKCTL1" || BitConverter.ToUInt32(b, 8) != 1
            || BitConverter.ToUInt32(b, 12) != ControlBytes || BitConverter.ToUInt32(b, 16) != (uint)pid)
            throw new InvalidDataException("Control ABI validation failed.");
        var c = new Control
        {
            Generation = BitConverter.ToUInt64(b, 32), Fps = BitConverter.ToUInt32(b, 56),
            BackendApi = BitConverter.ToUInt32(b, 60), BackendState = BitConverter.ToUInt32(b, 64),
            Terminal = BitConverter.ToUInt32(b, 68), Width = BitConverter.ToUInt32(b, 72),
            Height = BitConverter.ToUInt32(b, 76), FrameGeneration = BitConverter.ToUInt64(b, 80),
            Latest = BitConverter.ToUInt64(b, 112), Drops = BitConverter.ToUInt64(b, 120),
            Detours = BitConverter.ToUInt64(b, 128), Readbacks = BitConverter.ToUInt64(b, 136),
            LastDuration = BitConverter.ToInt64(b, 144), LastReadback = BitConverter.ToInt64(b, 152),
            MappingBytes = BitConverter.ToUInt64(b, 160)
        };
        Array.Copy(b, 40, c.Nonce, 0, 16);
        return c;
    }

    private static JsonObject ValidateFrameMap(MemoryMappedViewAccessor view, Control control)
    {
        byte[] h = new byte[128];
        view.ReadArray(0, h, 0, h.Length);
        if (Encoding.ASCII.GetString(h, 0, 8) != "RTHKFRM1" || BitConverter.ToUInt32(h, 8) != 1
            || BitConverter.ToUInt32(h, 12) != 128 || BitConverter.ToUInt64(h, 16) != control.FrameGeneration)
            throw new InvalidDataException("Frame-map ABI validation failed.");
        for (int i = 0; i < 16; i++) if (h[24 + i] != control.Nonce[i]) throw new InvalidDataException("Frame-map nonce mismatch.");
        uint width = BitConverter.ToUInt32(h, 40), height = BitConverter.ToUInt32(h, 44);
        uint stride = BitConverter.ToUInt32(h, 48);
        ulong slotStride = BitConverter.ToUInt64(h, 64), bytes = BitConverter.ToUInt64(h, 72);
        ulong expectedStride = (64UL + (ulong)stride * height + 63UL) & ~63UL;
        ulong expectedBytes = 128UL + 3UL * expectedStride;
        if (width != control.Width || height != control.Height || stride != width * 4
            || BitConverter.ToUInt32(h, 52) != 1 || BitConverter.ToUInt32(h, 56) != 3
            || BitConverter.ToUInt32(h, 60) != 64 || slotStride != expectedStride
            || bytes != expectedBytes || bytes != control.MappingBytes)
            throw new InvalidDataException("Frame-map layout validation failed.");
        return new JsonObject
        {
            ["control_mapping_bytes"] = ControlBytes, ["frame_mapping_bytes"] = bytes,
            ["slot_stride_bytes"] = slotStride, ["slot_count"] = 3, ["slot_header_bytes"] = 64,
            ["frame_header_bytes"] = 128, ["width"] = width, ["height"] = height, ["stride"] = stride
        };
    }

    private static JsonObject ControlJson(double elapsed, Control c) => new()
    {
        ["elapsed_seconds"] = elapsed, ["generation"] = c.Generation, ["frame_generation"] = c.FrameGeneration,
        ["capture_fps"] = c.Fps, ["backend_api"] = c.BackendApi, ["backend_state"] = c.BackendState,
        ["terminal_status"] = c.Terminal, ["width"] = c.Width, ["height"] = c.Height,
        ["latest_published_sequence"] = c.Latest, ["dropped_capture_ticks"] = c.Drops,
        ["detour_calls"] = c.Detours, ["completed_readbacks"] = c.Readbacks,
        ["last_present_duration_qpc"] = c.LastDuration, ["last_completed_readback_qpc"] = c.LastReadback,
        ["required_mapping_bytes"] = c.MappingBytes
    };

    private static JsonObject ProcessJson(double elapsed, Process fixture, Process core)
    {
        fixture.Refresh(); core.Refresh();
        return new JsonObject
        {
            ["elapsed_seconds"] = elapsed,
            ["fixture_cpu_seconds"] = fixture.TotalProcessorTime.TotalSeconds,
            ["fixture_working_set_bytes"] = fixture.WorkingSet64,
            ["fixture_peak_working_set_bytes"] = fixture.PeakWorkingSet64,
            ["fixture_private_bytes"] = fixture.PrivateMemorySize64,
            ["core_cpu_seconds"] = core.TotalProcessorTime.TotalSeconds,
            ["core_working_set_bytes"] = core.WorkingSet64,
            ["core_peak_working_set_bytes"] = core.PeakWorkingSet64,
            ["core_private_bytes"] = core.PrivateMemorySize64
        };
    }

    private static void WriteJson(string path, JsonNode value) =>
        File.WriteAllText(path, value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}
'@

try {
    $fixtureExe = Join-Path $repoRoot 'ReTran.OCR\hook\target\release\d3d11_fixture.exe'
    $cargoDll = Join-Path $repoRoot 'ReTran.OCR\hook\target\release\retran_hook.dll'
    $coreDirectory = Join-Path $repoRoot 'ReTran.Core\bin\Debug\net10.0-windows'
    $coreAssembly = Join-Path $coreDirectory 'ReTran.Core.dll'
    $nativeDll = Join-Path $coreDirectory 'native\retran_hook.dll'
    foreach ($required in @($fixtureExe, $cargoDll, $coreAssembly, $nativeDll)) {
        Assert-True ([IO.File]::Exists($required)) "Required local build artifact is missing: $required"
    }
    $hookHash = (Get-FileHash -LiteralPath $cargoDll -Algorithm SHA256).Hash
    Assert-True ($hookHash -eq (Get-FileHash -LiteralPath $nativeDll -Algorithm SHA256).Hash) 'Core output hook hash differs from Cargo output; run Tools/Hook/BuildHook.ps1 and rebuild Core.'

    $cpu = @(Get-CimInstance Win32_Processor)
    $computer = Get-CimInstance Win32_ComputerSystem
    $gpus = @(Get-CimInstance Win32_VideoController)
    $logicalProcessors = ($cpu | Measure-Object -Property NumberOfLogicalProcessors -Sum).Sum
    Assert-True ($logicalProcessors -gt 0) 'Could not determine logical processor count.'
    $machine = [ordered]@{
        cpu = @($cpu | ForEach-Object { $_.Name })
        logical_processors = $logicalProcessors
        total_physical_memory_bytes = $computer.TotalPhysicalMemory
        gpu = @($gpus | ForEach-Object { [ordered]@{ name = $_.Name; driver_version = $_.DriverVersion } })
        os = (Get-CimInstance Win32_OperatingSystem).Caption
        captured_utc = [DateTimeOffset]::UtcNow.ToString('O')
    }
    [IO.File]::WriteAllText((Join-Path $runDirectory 'machine.json'), ($machine | ConvertTo-Json -Depth 6))

    $harnessProjectDirectory = Join-Path $runDirectory 'harness-project'
    New-Item -ItemType Directory -Force -Path $harnessProjectDirectory | Out-Null
    $escapedCoreAssembly = [Security.SecurityElement]::Escape($coreAssembly)
    $project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>ReTranHookPerfHarness</AssemblyName>
    <RestoreSources></RestoreSources>
  </PropertyGroup>
  <ItemGroup><Reference Include="ReTran.Core"><HintPath>$escapedCoreAssembly</HintPath><Private>true</Private></Reference></ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $harnessProjectDirectory 'ReTranHookPerfHarness.csproj'), $project)
    [IO.File]::WriteAllText((Join-Path $harnessProjectDirectory 'Program.cs'), $harnessSource)
    $buildLog = Join-Path $runDirectory 'harness-build.log'
    & dotnet build (Join-Path $harnessProjectDirectory 'ReTranHookPerfHarness.csproj') --nologo *> $buildLog
    Assert-True ($LASTEXITCODE -eq 0) "Temporary Core capture harness build failed; see $buildLog"
    $harnessDirectory = Join-Path $harnessProjectDirectory 'bin\Debug\net10.0-windows'
    $harnessExe = Join-Path $harnessDirectory 'ReTranHookPerfHarness.exe'
    Assert-True ([IO.File]::Exists($harnessExe)) "Harness executable missing: $harnessExe"
    New-Item -ItemType Directory -Force -Path (Join-Path $harnessDirectory 'native') | Out-Null
    Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $harnessDirectory 'native\retran_hook.dll') -Force
    Assert-True ($hookHash -eq (Get-FileHash -LiteralPath (Join-Path $harnessDirectory 'native\retran_hook.dll') -Algorithm SHA256).Hash) 'Harness hook hash mismatch.'

    $script:activeFixture = Start-Fixture 'baseline' $BaselineFrames
    $baseline = $script:activeFixture
    $baselineWatch = [Diagnostics.Stopwatch]::StartNew()
    $baselineCpuStart = $baseline.Process.TotalProcessorTime.TotalSeconds
    Assert-True $baseline.Process.WaitForExit(120000) 'Baseline fixture did not finish within 120 seconds.'
    $baselineWatch.Stop()
    $baselineEvidence = Stop-Fixture $baseline
    $script:activeFixture = $null
    $baselineReport = [IO.File]::ReadAllText($baseline.ReportPath) | ConvertFrom-Json
    $baselineCpuSeconds = $baseline.Process.TotalProcessorTime.TotalSeconds - $baselineCpuStart
    $baselineFps = $baselineReport.present_calls / $baselineWatch.Elapsed.TotalSeconds
    Assert-Measurement 'baseline.fixture_self_check' ($baselineReport.status -eq 'ok' -and $baselineReport.present_calls -eq $BaselineFrames -and $baselineReport.self_check.exact_bgra_match) $baselineReport
    $baselineResult = [ordered]@{
        frames = $BaselineFrames
        elapsed_seconds = $baselineWatch.Elapsed.TotalSeconds
        fps = $baselineFps
        cpu_seconds = $baselineCpuSeconds
        process = $baselineEvidence
        note = 'Separate unhooked fixed-frame process; elapsed starts after FIXTURE_READY and includes final report/close.'
    }
    [IO.File]::WriteAllText((Join-Path $runDirectory 'baseline.json'), ($baselineResult | ConvertTo-Json -Depth 8))

    $script:activeFixture = Start-Fixture 'measured' 0
    $ready = $script:activeFixture.Ready
    Assert-Measurement 'fixture.preexisting_windowed_bgra' ($ready.mode -eq 'windowed' -and $ready.format -eq 'BGRA8' -and $ready.width -eq 640 -and $ready.height -eq 360 -and $ready.swapchain_preexisting -and -not $ready.fullscreen) $ready

    $harnessStart = [Diagnostics.ProcessStartInfo]::new()
    $harnessStart.FileName = $harnessExe
    $harnessStart.UseShellExecute = $false
    $harnessStart.CreateNoWindow = $true
    $harnessStart.RedirectStandardOutput = $true
    $harnessStart.RedirectStandardError = $true
    foreach ($argument in @($ready.pid.ToString(), $ready.hwnd, $runDirectory)) { $harnessStart.ArgumentList.Add($argument) }
    $script:activeHarness = [Diagnostics.Process]::new()
    $script:activeHarness.StartInfo = $harnessStart
    Assert-True $script:activeHarness.Start() 'Could not start Core capture harness.'
    $harnessStdout = $script:activeHarness.StandardOutput.ReadToEndAsync()
    $harnessStderr = $script:activeHarness.StandardError.ReadToEndAsync()
    Wait-File (Join-Path $runDirectory 'harness-ready.json') 30 {
        if ($script:activeHarness.HasExited) { "Harness exited $($script:activeHarness.ExitCode): $($harnessStderr.GetAwaiter().GetResult())" }
        else { 'Harness is still running but has not written harness-ready.json.' }
    }

    $references = @(Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName
    Add-Type -TypeDefinition $samplerSource -Language CSharp -ReferencedAssemblies $references
    [IO.File]::WriteAllText((Join-Path $runDirectory 'measurement.start'), 'start')
    Wait-File (Join-Path $runDirectory 'harness-measurement-started.json') 10 { 'Harness did not acknowledge measurement start.' }

    $script:gpuJob = Start-Job -ScriptBlock {
        param($FixturePid, $CorePid, $StopPath, $OutputPath)
        $paths = @('\GPU Process Memory(*)\Local Usage', '\GPU Process Memory(*)\Dedicated Usage', '\GPU Process Memory(*)\Shared Usage')
        $rows = [Collections.Generic.List[object]]::new()
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $sample = 0
        while (-not [IO.File]::Exists($StopPath) -and $watch.Elapsed.TotalSeconds -lt 90) {
            $fixtureProcess = Get-Process -Id $FixturePid -ErrorAction Stop
            $coreProcess = Get-Process -Id $CorePid -ErrorAction Stop
            $row = [ordered]@{
                sample = $sample++
                elapsed_seconds = $watch.Elapsed.TotalSeconds
                utc = [DateTimeOffset]::UtcNow.ToString('O')
                fixture_working_set_bytes = $fixtureProcess.WorkingSet64
                fixture_peak_working_set_bytes = $fixtureProcess.PeakWorkingSet64
                core_working_set_bytes = $coreProcess.WorkingSet64
                core_peak_working_set_bytes = $coreProcess.PeakWorkingSet64
                fixture = $null
                core = $null
                counter_error = $null
            }
            try {
                $counterSamples = (Get-Counter -Counter $paths -ErrorAction Stop).CounterSamples
                foreach ($role in @(@{ Name = 'fixture'; Pid = $FixturePid }, @{ Name = 'core'; Pid = $CorePid })) {
                    $matching = @($counterSamples | Where-Object { $_.InstanceName -like "pid_$($role.Pid)_luid*" })
                    if ($matching.Count -eq 0) {
                        $row[$role.Name] = [ordered]@{ status = 'no_pid_instance'; local_bytes = $null; dedicated_bytes = $null; shared_bytes = $null }
                        continue
                    }
                    $values = @{}
                    foreach ($kind in @('local', 'dedicated', 'shared')) {
                        $values[$kind] = ($matching | Where-Object { $_.Path.EndsWith("\$kind usage", [StringComparison]::OrdinalIgnoreCase) } | Measure-Object -Property CookedValue -Sum).Sum
                    }
                    $row[$role.Name] = [ordered]@{ status = 'measured'; local_bytes = $values.local; dedicated_bytes = $values.dedicated; shared_bytes = $values.shared }
                }
            }
            catch { $row.counter_error = $_.Exception.Message }
            $rows.Add([pscustomobject]$row)
            Start-Sleep -Seconds 1
        }
        if ($rows.Count -eq 0) { throw 'Resource sampler collected no rows.' }
        [IO.File]::WriteAllText($OutputPath, ([ordered]@{ samples = $rows } | ConvertTo-Json -Depth 6))
    } -ArgumentList $ready.pid, $script:activeHarness.Id, (Join-Path $runDirectory 'measurement.stop'), (Join-Path $runDirectory 'resource-samples.json')

    try {
        [ControlSampler]::Run($ready.pid, $script:activeHarness.Id, $runDirectory, $Seconds)
    }
    finally {
        [IO.File]::WriteAllText((Join-Path $runDirectory 'measurement.stop'), 'stop')
    }
    Assert-True $script:activeHarness.WaitForExit(15000) 'Core capture harness did not stop within 15 seconds.'
    Assert-True ($script:activeHarness.ExitCode -eq 0) "Core capture harness exited $($script:activeHarness.ExitCode): $($harnessStderr.GetAwaiter().GetResult())"
    Assert-True ($null -ne (Wait-Job $script:gpuJob -Timeout 30)) 'Resource sampler did not finish.'
    Receive-Job $script:gpuJob | Out-Null
    Remove-Job $script:gpuJob -Force

    $measuredEvidence = Stop-Fixture $script:activeFixture
    $script:activeFixture = $null
    $fixtureReport = [IO.File]::ReadAllText($measuredEvidence.report_path) | ConvertFrom-Json
    $harnessFinal = [IO.File]::ReadAllText((Join-Path $runDirectory 'harness-final.json')) | ConvertFrom-Json
    [IO.File]::WriteAllText((Join-Path $runDirectory 'harness-stdout.log'), $harnessStdout.GetAwaiter().GetResult())
    [IO.File]::WriteAllText((Join-Path $runDirectory 'harness-stderr.log'), $harnessStderr.GetAwaiter().GetResult())
    Assert-Measurement 'fixture.native_self_check' ($fixtureReport.status -eq 'ok' -and $fixtureReport.self_check.exact_bgra_match -and $fixtureReport.present_calls -gt 0) $fixtureReport
    Assert-Measurement 'core.real_frames_valid' ($harnessFinal.validation_errors -eq 0 -and $harnessFinal.frames -gt 0) $harnessFinal
    Assert-Measurement 'cleanup.processes' ($script:activeHarness.HasExited -and $measuredEvidence.exit_code -eq 0) @{ harness_exit = $script:activeHarness.ExitCode; fixture = $measuredEvidence }

    $sampler = [IO.File]::ReadAllText((Join-Path $runDirectory 'sampler-result.json')) | ConvertFrom-Json
    $detours = [IO.File]::ReadAllText((Join-Path $runDirectory 'detour-timings.json')) | ConvertFrom-Json
    $readbacks = [IO.File]::ReadAllText((Join-Path $runDirectory 'readback-timings.json')) | ConvertFrom-Json
    $processSamples = @(([IO.File]::ReadAllText((Join-Path $runDirectory 'process-samples.json')) | ConvertFrom-Json).samples)
    $resourceSamples = @(([IO.File]::ReadAllText((Join-Path $runDirectory 'resource-samples.json')) | ConvertFrom-Json).samples)
    $gpuSamples = $resourceSamples
    $initial = $sampler.initial_control
    $final = $sampler.final_control
    $detourDelta = $final.detour_calls - $initial.detour_calls
    $readbackDelta = $final.completed_readbacks - $initial.completed_readbacks
    $dropDelta = $final.dropped_capture_ticks - $initial.dropped_capture_ticks
    Assert-Measurement 'window.exact_60_seconds' ($sampler.elapsed_seconds -ge 60 -and $sampler.elapsed_seconds -lt 61) $sampler.elapsed_seconds
    Assert-Measurement 'hook.actual_detours_and_readbacks' ($detourDelta -gt 0 -and $readbackDelta -gt 0 -and $final.terminal_status -eq 0) @{ detours = $detourDelta; readbacks = $readbackDelta; terminal = $final.terminal_status }
    $detourCoverage = $(if ($sampler.detour_eligible_count -gt 0) { $sampler.detour_sample_count / $sampler.detour_eligible_count } else { 0 })
    Assert-Measurement 'detour.control_sample_coverage' ($detourCoverage -ge 0.99 -and $sampler.detour_sample_count + $sampler.detour_missed_count -eq $sampler.detour_eligible_count -and $detours.samples.Count -gt 0) @{ samples = $sampler.detour_sample_count; eligible = $sampler.detour_eligible_count; missed = $sampler.detour_missed_count; coverage = $detourCoverage }
    Assert-Measurement 'readback.complete_control_samples' ($sampler.readback_missed_count -eq 0 -and $sampler.readback_pair_errors -eq 0 -and $readbacks.samples.Count -eq $readbackDelta) @{ samples = $readbacks.samples.Count; readbacks = $readbackDelta; missed = $sampler.readback_missed_count; pair_errors = $sampler.readback_pair_errors }
    Assert-Measurement 'process.cpu_boundaries_cover_window' ($processSamples.Count -eq 2 -and $processSamples[-1].elapsed_seconds -ge 60) $processSamples.Count
    Assert-Measurement 'resource.samples_present' ($resourceSamples.Count -ge 2) $resourceSamples.Count

    $firstProcess = $processSamples[0]
    $lastProcess = $processSamples[-1]
    $elapsed = [double]$sampler.elapsed_seconds
    $fixtureCpuSeconds = $lastProcess.fixture_cpu_seconds - $firstProcess.fixture_cpu_seconds
    $coreCpuSeconds = $lastProcess.core_cpu_seconds - $firstProcess.core_cpu_seconds
    $fixtureOneCore = 100.0 * $fixtureCpuSeconds / $elapsed
    $coreOneCore = 100.0 * $coreCpuSeconds / $elapsed
    $fixtureTotal = $fixtureOneCore / $logicalProcessors
    $coreTotal = $coreOneCore / $logicalProcessors
    $subsetTotal = $fixtureTotal + $coreTotal
    $hookedFps = $detourDelta / $elapsed
    $fpsDeltaPercent = 100.0 * ($hookedFps - $baselineFps) / $baselineFps
    $detourMs = @($detours.samples | ForEach-Object { [double]$_.duration_ms })
    $readbackMs = @($readbacks.samples | ForEach-Object { [double]$_.latency_ms })

    function Get-RamSummary([string]$Prefix) {
        $workingName = "${Prefix}_working_set_bytes"
        $peakName = "${Prefix}_peak_working_set_bytes"
        $working = @($resourceSamples | ForEach-Object { [double]$_.PSObject.Properties[$workingName].Value })
        $peak = @($resourceSamples | ForEach-Object { [double]$_.PSObject.Properties[$peakName].Value })
        return [ordered]@{
            working_set_mean_bytes = ($working | Measure-Object -Average).Average
            working_set_max_bytes = ($working | Measure-Object -Maximum).Maximum
            peak_working_set_max_bytes = ($peak | Measure-Object -Maximum).Maximum
        }
    }
    function Get-GpuSummary([string]$Role) {
        $measured = @($gpuSamples | Where-Object { $null -ne $_.$Role -and $_.$Role.status -eq 'measured' })
        if ($measured.Count -eq 0) {
            return [ordered]@{ status = 'unavailable'; reason = 'No PID GPU Process Memory instance was observed.'; local_mean_bytes = $null; local_max_bytes = $null; dedicated_max_bytes = $null; shared_max_bytes = $null }
        }
        return [ordered]@{
            status = 'measured'
            sample_count = $measured.Count
            local_mean_bytes = ($measured | ForEach-Object { [double]$_.$Role.local_bytes } | Measure-Object -Average).Average
            local_max_bytes = ($measured | ForEach-Object { [double]$_.$Role.local_bytes } | Measure-Object -Maximum).Maximum
            dedicated_max_bytes = ($measured | ForEach-Object { [double]$_.$Role.dedicated_bytes } | Measure-Object -Maximum).Maximum
            shared_max_bytes = ($measured | ForEach-Object { [double]$_.$Role.shared_bytes } | Measure-Object -Maximum).Maximum
        }
    }

    $captureBreach = $coreTotal -ge 2.0
    $totalBreach = $subsetTotal -ge 8.0
    $breach = Test-BudgetBreach $coreTotal $subsetTotal
    $limitations = @(
        'Only the repository windowed D3D11 fixture was injected; no real game was designated or measured.',
        'Core means a separate temporary .NET harness hosting the real ReTran.Core HookSessionManager/HookCaptureSource; it is not ReTran.Core.exe and excludes OCR, annotation, translation, App and WebView work.',
        'Capture CPU gate uses total Core-harness CPU as the available capture-path proxy; native detour CPU inside the fixture cannot be isolated from renderer CPU, so capture <2% remains OPEN when the proxy is below 2%.',
        'The measured CPU total is fixture + Core harness only, not App + Core + real sidecar and not the gaming + streaming budget total.',
        'No real OCR sidecar, external provider, OBS, streaming, screenshots or exclusive mode was used.',
        'Detour duration is native QPC wall time for capture work before the original Present, not CPU time and not original Present duration.',
        'Readback latency is submission QPC to native completion after Map/copy/publication; the sampler reads control data without consuming frames.',
        'Detour percentiles use completed detours followed by another observed Present start; eligible calls with no observed duration are counted as missed and coverage must be at least 99%. FPS uses all detour-call deltas.',
        'Baseline FPS is a separate fixed-frame unhooked process and includes final report/close; it is not a simultaneous before/after measurement.',
        'GPU values are Windows GPU Process Memory counters summed across PID/LUID instances; missing instances are unavailable, never zero.',
        'Measurement controller, build, baseline and GPU sampler processes are excluded from attributed CPU; background machine load was not controlled.'
    )
    $open = [ordered]@{
        capture_cpu_below_2_percent = $(if ($captureBreach) { 'BREACH' } else { 'OPEN: native in-fixture capture CPU is not isolated; Core-harness proxy is below 2%.' })
        total_app_core_sidecar_below_8_percent = $(if ($totalBreach) { 'BREACH: measured fixture+Core subset is already at least 8%.' } else { 'OPEN: only measured fixture+Core subset is below 8%; App and real sidecar absent.' })
        total_ram_below_500_mb = 'OPEN: App and real sidecar absent; only fixture+Core process RAM measured.'
        game_and_streaming = 'OPEN: no user-approved offline game or streaming workload.'
        real_sidecar = 'OPEN: not started or measured.'
        obs_gpu_raster = 'OPEN: OBS not started or measured.'
        exclusive_acceptance = 'OPEN: T019/T027 exclusive acceptance was not run.'
    }
    $summary = [ordered]@{
        schema_version = 1
        status = $(if ($breach) { 'BREACH' } else { 'MEASURED' })
        mode = $Mode.ToLowerInvariant()
        scope = 'Local repository fixture + real native hook + separate Core capture harness only.'
        requested_window_seconds = $Seconds
        measured_window_seconds = $elapsed
        configuration = [ordered]@{ fixture_width = 640; fixture_height = 360; capture_fps = 10; core_configuration = 'Debug'; fixture_configuration = 'Release'; hook_sha256 = $hookHash; baseline_frames = $BaselineFrames }
        machine = $machine
        cpu = [ordered]@{
            methodology = "Process TotalProcessorTime deltas / $elapsed seconds; total-machine percent = one-logical-processor percent / $logicalProcessors. Controller excluded."
            fixture = [ordered]@{ cpu_seconds = $fixtureCpuSeconds; one_logical_processor_percent = $fixtureOneCore; total_machine_percent = $fixtureTotal }
            core_capture_harness = [ordered]@{ cpu_seconds = $coreCpuSeconds; one_logical_processor_percent = $coreOneCore; total_machine_percent = $coreTotal }
            app = [ordered]@{ status = 'not_present'; total_machine_percent = $null }
            real_sidecar = [ordered]@{ status = 'not_present'; total_machine_percent = $null }
            measured_fixture_core_subset_total_machine_percent = $subsetTotal
        }
        latency_ms = [ordered]@{
            percentile_method = 'nearest-rank over observed actual control-data samples'
            detour = [ordered]@{ count = $detourMs.Count; eligible = $sampler.detour_eligible_count; coverage_percent = 100.0 * $detourCoverage; p50 = (Get-Percentile $detourMs 0.50); p95 = (Get-Percentile $detourMs 0.95); missed = $sampler.detour_missed_count }
            readback = [ordered]@{ count = $readbackMs.Count; p50 = (Get-Percentile $readbackMs 0.50); p95 = (Get-Percentile $readbackMs 0.95); missed = $sampler.readback_missed_count; pair_errors = $sampler.readback_pair_errors }
        }
        drops = [ordered]@{ dropped_capture_ticks = $dropDelta; initial = $initial.dropped_capture_ticks; final = $final.dropped_capture_ticks }
        fps = [ordered]@{ baseline_unhooked = $baselineFps; hooked_detour_calls = $hookedFps; delta_percent = $fpsDeltaPercent; baseline_method = $baselineResult.note; core_delivered_frames = $harnessFinal.frames; core_elapsed_seconds = $harnessFinal.elapsed_seconds }
        ram = [ordered]@{ fixture = (Get-RamSummary 'fixture'); core_capture_harness = (Get-RamSummary 'core'); app = 'not_present'; real_sidecar = 'not_present' }
        vram = [ordered]@{ fixture = (Get-GpuSummary 'fixture'); core_capture_harness = (Get-GpuSummary 'core'); counter_paths = @('\GPU Process Memory(*)\Local Usage', '\GPU Process Memory(*)\Dedicated Usage', '\GPU Process Memory(*)\Shared Usage') }
        mapping = $sampler.frame_mapping
        budget = [ordered]@{ capture_proxy_total_machine_percent = $coreTotal; capture_threshold_percent = 2; capture_breach = $captureBreach; measured_subset_total_machine_percent = $subsetTotal; total_threshold_percent = 8; total_breach = $totalBreach }
        open = $open
        limitations = $limitations
        assertions = $assertions
        raw_evidence = [ordered]@{ directory = $runDirectory; machine = 'machine.json'; baseline = 'baseline.json + baseline-fixture-report.json'; fixture_report = 'measured-fixture-report.json'; sampler = 'sampler-result.json'; detours = 'detour-timings.json'; readbacks = 'readback-timings.json'; controls = 'control-snapshots.json'; processes = 'process-samples.json'; gpu = 'resource-samples.json'; harness = 'harness-ready.json, harness-final.json, harness-build.log, harness-stdout.log, harness-stderr.log' }
    }
    [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 12))

    $verified = [IO.File]::ReadAllText($summaryPath) | ConvertFrom-Json
    Assert-True ($verified.schema_version -eq 1 -and $verified.requested_window_seconds -eq 60) 'Summary schema/window validation failed.'
    Assert-True ($verified.latency_ms.detour.p50 -ge 0 -and $verified.latency_ms.detour.p95 -ge $verified.latency_ms.detour.p50) 'Detour percentile validation failed.'
    Assert-True ($verified.latency_ms.readback.p50 -ge 0 -and $verified.latency_ms.readback.p95 -ge $verified.latency_ms.readback.p50) 'Readback percentile validation failed.'
    Assert-True ($verified.mapping.control_mapping_bytes -eq 256 -and $verified.mapping.frame_mapping_bytes -gt 0) 'Mapping summary validation failed.'
    Assert-True ([Math]::Abs($verified.cpu.measured_fixture_core_subset_total_machine_percent - ($verified.cpu.fixture.total_machine_percent + $verified.cpu.core_capture_harness.total_machine_percent)) -lt 0.000001) 'CPU total validation failed.'
    Assert-True ($verified.open.exclusive_acceptance.StartsWith('OPEN:')) 'Exclusive acceptance must remain OPEN.'
    Assert-True (($verified.status -eq 'BREACH') -eq $breach) 'Budget verdict does not match measured thresholds.'
    foreach ($relative in @('machine.json', 'baseline.json', 'measured-fixture-report.json', 'sampler-result.json', 'detour-timings.json', 'readback-timings.json', 'control-snapshots.json', 'process-samples.json', 'resource-samples.json', 'harness-final.json')) {
        Assert-True ((Get-Item -LiteralPath (Join-Path $runDirectory $relative)).Length -gt 0) "Raw evidence missing or empty: $relative"
    }
    Write-Host "D3D11 hook fixture measurement: $($verified.status)"
    Write-Host "Detour p50/p95: $($verified.latency_ms.detour.p50) / $($verified.latency_ms.detour.p95) ms; readback: $($verified.latency_ms.readback.p50) / $($verified.latency_ms.readback.p95) ms"
    Write-Host "Core proxy CPU: $coreTotal% total machine; fixture+Core subset: $subsetTotal% total machine"
    Write-Host "Evidence: $runDirectory"
    if ($breach) { exit 2 }
    exit 0
}
catch {
    $fallback = [ordered]@{
        schema_version = 1
        status = 'FAIL'
        mode = $Mode.ToLowerInvariant()
        scope = 'Measurement failed; no performance or acceptance claim.'
        requested_window_seconds = $Seconds
        harness_error = $_.Exception.ToString()
        assertions = $assertions
        exclusive_acceptance = 'OPEN'
        evidence_directory = $runDirectory
    }
    [IO.File]::WriteAllText($summaryPath, ($fallback | ConvertTo-Json -Depth 10))
    Write-Error $_.Exception.ToString() -ErrorAction Continue
    Write-Host "Evidence: $runDirectory"
    exit 1
}
finally {
    if ($null -ne $script:activeHarness -and -not $script:activeHarness.HasExited) {
        try { [IO.File]::WriteAllText((Join-Path $runDirectory 'measurement.stop'), 'stop') } catch {}
        if (-not $script:activeHarness.WaitForExit(5000)) { $script:activeHarness.Kill($true) }
    }
    if ($null -ne $script:activeFixture) {
        try { Stop-Fixture $script:activeFixture | Out-Null } catch { if (-not $script:activeFixture.Process.HasExited) { $script:activeFixture.Process.Kill($true) } }
    }
    if ($null -ne $script:gpuJob) {
        if ($script:gpuJob.State -eq 'Running') { $script:gpuJob | Stop-Job -ErrorAction SilentlyContinue }
        $script:gpuJob | Remove-Job -Force -ErrorAction SilentlyContinue
    }
}
