[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Windowed', 'Exclusive', 'Consent', 'CoreHost')]
    [string]$Mode,

    [ValidateRange(10, [int]::MaxValue)]
    [int]$RestartCycles = 10,

    [ValidateSet('flip-discard', 'discard', 'sequential')]
    [string]$SwapEffect = 'flip-discard',

    [string]$CoreHostFixture = '',
    [string]$CoreHostCoreDirectory = '',
    [string]$CoreHostEvidenceDirectory = '',
    [int]$CoreHostProcessId = 0,
    [string]$CoreHostHwnd = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Mode -eq 'Exclusive' -and $RestartCycles -lt 10) {
    throw 'RestartCycles must be at least 10 for Exclusive mode.'
}
if ($Mode -eq 'Windowed' -and $SwapEffect -ne 'flip-discard') {
    throw 'SwapEffect must be flip-discard for Windowed mode; windowed fixtures never receive exclusive transition arguments.'
}
if ($Mode -eq 'CoreHost' -and
    ([string]::IsNullOrWhiteSpace($CoreHostFixture) -or
     [string]::IsNullOrWhiteSpace($CoreHostCoreDirectory) -or
     [string]::IsNullOrWhiteSpace($CoreHostEvidenceDirectory) -or
     $CoreHostProcessId -le 0 -or
     [string]::IsNullOrWhiteSpace($CoreHostHwnd))) {
    throw 'CoreHost mode requires fixture, Core directory, evidence directory, target PID and target HWND.'
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$evidenceRoot = Join-Path $env:LOCALAPPDATA 'Temp\opencode\retran-hook'
$runDirectory = if ($Mode -eq 'CoreHost') {
    [IO.Path]::GetFullPath($CoreHostEvidenceDirectory)
} else {
    Join-Path $evidenceRoot ("acceptance-{0}-{1:yyyyMMdd-HHmmss}-{2}" -f $Mode.ToLowerInvariant(), [DateTimeOffset]::UtcNow, [Guid]::NewGuid().ToString('N'))
}
New-Item -ItemType Directory -Force -Path $runDirectory | Out-Null
$summaryPath = Join-Path $runDirectory 'summary.json'
$assertionNames = if ($Mode -eq 'CoreHost') {
    @()
} elseif ($Mode -eq 'Consent') {
    @(
        'consent.cancel_no_grant_start_or_injection',
        'consent.allow_one_grant_then_inspected_start',
        'consent.changed_hash_requires_new_grant',
        'permit.wrong_pid_denied_zero_injection',
        'permit.wrong_hwnd_denied_zero_injection',
        'permit.malformed_denied_zero_injection',
        'permit.missing_denied_zero_injection',
        'permit.expired_denied_zero_injection',
        'permit.already_used_denied_zero_injection',
        'revoke.active_disables_stops_and_denies_next_start',
        'revoke.pending_cancels_and_denies_next_start',
        'revoke.cleanup_failure_never_reenables',
        'source.screen_start_unchanged_zero_injection',
        'source.window_start_unchanged_zero_injection'
    )
} else {
    $acceptanceAssertions = @(
        'fixture.preexisting_swapchain',
        'identity.consented_hwnd',
        'consent.other_hwnd_denied',
        'capture.exact_bgra_strict_sequences',
        'capture.selected_hwnd_isolation',
        'translation.frame_translated'
    )
    if ($Mode -eq 'Exclusive') {
        $acceptanceAssertions += @(
            'lifecycle.stop_start_cycles',
            'lifecycle.no_post_stop_frames',
            'lifecycle.bounded_resources',
            'stimulus.resize',
            'stimulus.alt_tab',
            'lifecycle.game_exit',
            'lifecycle.core_loss',
            'lifecycle.readback_stall'
        )
    }
    $acceptanceAssertions += @(
        'capture.unsupported_format_typed_reason',
        'fixture.native_self_check',
        'cleanup.processes_display'
    )
    $acceptanceAssertions
}
$source = @'
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.JsonRpc;
using ReTran.Core.Ocr;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve;
using ReTran.Core.Translate;

namespace ReTranHookAcceptance
{
    public static class Driver
    {
        public static async Task<string> RunAsync(
            string fixturePath, string coreDirectory, string evidenceDirectory, string mode,
            int requestedRestartCycles, string requestedSwapEffect, string scriptPath)
        {
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver = (context, assemblyName) =>
            {
                string candidate = Path.Combine(coreDirectory, assemblyName.Name + ".dll");
                return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
            };
            AssemblyLoadContext.Default.Resolving += resolver;
            try
            {
                return await new AcceptanceRun(
                    fixturePath, coreDirectory, evidenceDirectory, mode,
                    requestedRestartCycles, requestedSwapEffect, scriptPath)
                    .ExecuteAsync().ConfigureAwait(false);
            }
            finally
            {
                AssemblyLoadContext.Default.Resolving -= resolver;
            }
        }

        public static async Task<int> RunCoreHostAsync(
            string fixturePath, string coreDirectory, string evidenceDirectory,
            int processId, string hwnd)
        {
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver = (context, assemblyName) =>
            {
                string candidate = Path.Combine(coreDirectory, assemblyName.Name + ".dll");
                return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
            };
            AssemblyLoadContext.Default.Resolving += resolver;
            try
            {
                return await new CoreHostRun(
                    fixturePath, coreDirectory, evidenceDirectory, processId, hwnd)
                    .ExecuteAsync().ConfigureAwait(false);
            }
            finally
            {
                AssemblyLoadContext.Default.Resolving -= resolver;
            }
        }
    }

    internal sealed class AcceptanceRun
    {
        private static string[] GetAssertionNames(string mode)
        {
            var names = new List<string>
            {
                "fixture.preexisting_swapchain",
                "identity.consented_hwnd",
                "consent.other_hwnd_denied",
                "capture.exact_bgra_strict_sequences",
                "capture.selected_hwnd_isolation",
                "translation.frame_translated"
            };
            if (mode == "exclusive")
            {
                names.Add("lifecycle.stop_start_cycles");
                names.Add("lifecycle.no_post_stop_frames");
                names.Add("lifecycle.bounded_resources");
                names.Add("stimulus.resize");
                names.Add("stimulus.alt_tab");
                names.Add("lifecycle.game_exit");
                names.Add("lifecycle.core_loss");
                names.Add("lifecycle.readback_stall");
            }
            names.Add("capture.unsupported_format_typed_reason");
            names.Add("fixture.native_self_check");
            names.Add("cleanup.processes_display");
            return names.ToArray();
        }

        private readonly string _fixturePath;
        private readonly string _coreDirectory;
        private readonly string _directory;
        private readonly string _mode;
        private readonly int _requestedRestartCycles;
        private readonly string _requestedSwapEffect;
        private readonly string _scriptPath;
        private readonly string _fixtureHash;
        private readonly JsonArray _assertions = new();
        private readonly JsonArray _processes = new();
        private readonly JsonObject _summary = new();
        private readonly List<JsonObject> _lifecycleCycles = new();
        private readonly List<JsonObject> _resourceSamples = new();
        private readonly DisplaySnapshot _displayBefore;
        private bool _preStimulusNativeSelfCheckPassed;
        private bool _coreHostProcessStarted;
        private readonly StringWriter _coreErrors = new();
        private const int MaxHandleGrowth = 32;
        private const long MaxWorkingSetGrowthBytes = 16L * 1024 * 1024;

        private Fixture? _selected;
        private Fixture? _decoy;
        private Fixture? _unsupported;
        private HookSessionManager? _manager;
        private PipelineHost? _host;
        private FakeOcr? _ocr;
        private FakeTranslator? _translator;
        private LoopTransport? _transport;
        private CancellationTokenSource? _serverCts;
        private Task? _serverTask;
        private readonly List<string> _cleanupErrors = new();

        public AcceptanceRun(
            string fixturePath, string coreDirectory, string evidenceDirectory, string mode,
            int requestedRestartCycles, string requestedSwapEffect, string scriptPath)
        {
            _fixturePath = Path.GetFullPath(fixturePath);
            _coreDirectory = Path.GetFullPath(coreDirectory);
            _directory = Path.GetFullPath(evidenceDirectory);
            _mode = mode.ToLowerInvariant();
            _requestedRestartCycles = requestedRestartCycles;
            _requestedSwapEffect = requestedSwapEffect;
            _scriptPath = Path.GetFullPath(scriptPath);
            _fixtureHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_fixturePath))).ToLowerInvariant();
            _displayBefore = DisplaySnapshot.Capture();
            foreach (string name in GetAssertionNames(_mode))
            {
                _assertions.Add(new JsonObject
                {
                    ["name"] = name,
                    ["mode"] = _mode,
                    ["status"] = "unrun",
                    ["details"] = UnrunDetails(name)
                });
            }
        }

        public async Task<string> ExecuteAsync()
        {
            Directory.CreateDirectory(_directory);
            try
            {
                string decoyMode = _mode == "exclusive" ? "windowed" : _mode;
                bool exclusiveTransition = _mode == "exclusive";
                string expectedSwapEffect = _requestedSwapEffect == "flip-discard"
                    ? "FLIP_DISCARD" : _requestedSwapEffect.ToUpperInvariant().Replace('-', '_');
                int selectedWidth = exclusiveTransition ? _displayBefore.Width : 64;
                int selectedHeight = exclusiveTransition ? _displayBefore.Height : 48;
                int expectedRefreshNumerator = exclusiveTransition ? 0 : 60;
                int expectedRefreshDenominator = exclusiveTransition ? 0 : 1;
                _decoy = await StartFixtureAsync("decoy", decoyMode).ConfigureAwait(false);
                _selected = await StartFixtureAsync(
                    "selected", _mode, "bgra8", selectedWidth, selectedHeight,
                    setFullscreen: exclusiveTransition).ConfigureAwait(false);
                Require("fixture.preexisting_swapchain",
                    _selected.Mode == _mode && _selected.PresentApi == "Present" && _selected.Format == "BGRA8"
                    && _selected.Width == selectedWidth && _selected.Height == selectedHeight
                    && _selected.RefreshNumerator == expectedRefreshNumerator
                    && _selected.RefreshDenominator == expectedRefreshDenominator
                    && _selected.WindowedAtCreation
                    && _selected.AllowModeSwitch == exclusiveTransition
                    && _selected.Fullscreen == exclusiveTransition
                    && _selected.SwapEffect == expectedSwapEffect
                    && _selected.GetFullscreenStateHresult == "0x00000000"
                    && _decoy.Format == "BGRA8" && _decoy.Width == 64 && _decoy.Height == 48
                    && _decoy.RefreshNumerator == 60 && _decoy.RefreshDenominator == 1
                    && _decoy.SwapEffect == "FLIP_DISCARD"
                    && _decoy.WindowedAtCreation && !_decoy.AllowModeSwitch && !_decoy.Fullscreen
                    && _decoy.GetFullscreenStateHresult == "0x00000000" && _selected.SwapchainPreexisting
                    && _selected.ProcessId != _decoy.ProcessId && _selected.Hwnd != _decoy.Hwnd,
                    new { selected = _selected.Ready, decoy = _decoy.Ready, decoyMode, exclusiveTransition,
                        requestedSwapEffect = _requestedSwapEffect, expectedSwapEffect,
                        desktop = _displayBefore.Evidence });

                HookSessionManager inspectionManager = CreateManager(_coreDirectory);
                try
                {
                    JsonNode inspection = (await inspectionManager.InspectAsync(new JsonObject
                    {
                        ["hwnd"] = _selected.HwndHex
                    }, CancellationToken.None).ConfigureAwait(false))!;
                    Require("identity.consented_hwnd",
                        inspection?["processId"]?.GetValue<int>() == _selected.ProcessId
                        && string.Equals(inspection["path"]?.GetValue<string>(), _fixturePath, StringComparison.OrdinalIgnoreCase)
                        && inspection["sha256"]?.GetValue<string>() == _fixtureHash,
                        inspection);

                    string mismatch = "";
                    try
                    {
                        await inspectionManager.AuthorizeAsync(new JsonObject
                        {
                            ["processId"] = _selected.ProcessId,
                            ["hwnd"] = _decoy.HwndHex
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (RpcMethodException ex)
                    {
                        mismatch = ex.Message;
                    }
                    Require("consent.other_hwnd_denied", mismatch.Contains("capture-error:consent-denied", StringComparison.Ordinal),
                        new { selectedPid = _selected.ProcessId, decoyHwnd = _decoy.HwndHex, error = mismatch });
                }
                finally
                {
                    inspectionManager.Dispose();
                }

                int cycleCount = _mode == "exclusive" ? _requestedRestartCycles : 1;
                AddResourceSample("before_lifecycle");
                LifecycleCycle? previousCycle = null;
                for (int cycle = 1; cycle <= cycleCount; cycle++)
                {
                    LifecycleCycle current = await RunAuthorizedCycleAsync(cycle, previousCycle).ConfigureAwait(false);
                    current.Evidence["resource_sample"] = AddResourceSample("after_cycle_" + cycle);
                    _lifecycleCycles.Add(current.Evidence);
                    previousCycle = current;
                }
                AddResourceSample("after_lifecycle");

                JsonArray capturedFrames = _ocr!.Evidence;
                Require("capture.exact_bgra_strict_sequences",
                    _ocr.RealFrameCount >= 3 && _ocr.Error is null && _ocr.AllExactBgra && _ocr.StrictSequences
                    && capturedFrames.All(frame => frame?["width"]?.GetValue<int>() == _selected.Width
                        && frame["height"]?.GetValue<int>() == _selected.Height),
                    new { frames = capturedFrames, error = _ocr.Error,
                        actualBackBuffer = new { width = _selected.Width, height = _selected.Height } });

                bool decoyAlive = !_decoy.Process.HasExited;
                bool decoyHookLoaded = decoyAlive && _decoy.Process.Modules.Cast<ProcessModule>()
                    .Any(module => string.Equals(module.ModuleName, "retran_hook.dll", StringComparison.OrdinalIgnoreCase));
                bool decoyControlExists = ControlMappingExists(_decoy.ProcessId);
                Require("capture.selected_hwnd_isolation", decoyAlive && !decoyHookLoaded && !decoyControlExists,
                    new { selectedPid = _selected.ProcessId, selectedHwnd = _selected.HwndHex,
                        decoyPid = _decoy.ProcessId, decoyHwnd = _decoy.HwndHex,
                        decoyAlive, decoyHookLoaded, decoyControlExists });

                JsonObject? translated = _transport!.LatestTranslatedNotification();
                bool cachePut = _transport.HasCachePut("d3d11_fixture.exe", "fixture", "fake-vi:fixture");
                Require("translation.frame_translated",
                    translated?["w"]?.GetValue<int>() == _selected.Width
                    && translated["h"]?.GetValue<int>() == _selected.Height
                    && _translator!.CallCount > 0 && cachePut && _transport.HasTranslation("fake-vi:fixture"),
                    new { notification = translated, fakeTranslatorCalls = _translator!.CallCount,
                        fakeTranslatorInputs = _translator.Inputs, cachePut, externalProvider = false });

                if (_mode == "exclusive")
                {
                    RequireLifecycleAssertions();
                    await RunExclusiveStimuliAsync().ConfigureAwait(false);
                    await RunCoreLossStimulusAsync().ConfigureAwait(false);
                    await RunReadbackStallStimulusAsync().ConfigureAwait(false);
                }

                // End any residual session before a separate windowed non-BGRA fixture proves the
                // production detector from its real back buffer. No control status is written here.
                await StopPipelineAsync().ConfigureAwait(false);
                await _selected.CloseAsync().ConfigureAwait(false);
                await _decoy.CloseAsync().ConfigureAwait(false);
                await ProveUnsupportedFormatAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _summary["harness_error"] = ex.ToString();
            }
            finally
            {
                await CleanupAsync().ConfigureAwait(false);
                FinalizeEvidence();
            }

            return _summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        private async Task<Fixture> StartFixtureAsync(
            string role, string mode, string format = "bgra8", int width = 64, int height = 48,
            bool setFullscreen = false, int? resizeAt = null, int resizeWidth = 0, int resizeHeight = 0,
            int readbackStallDelayMs = 0, int readbackStallCount = 0)
        {
            var fixture = new Fixture(
                _fixturePath, role, mode, format, width, height, _directory,
                setFullscreen, _requestedSwapEffect, resizeAt, resizeWidth, resizeHeight,
                readbackStallDelayMs, readbackStallCount);
            _processes.Add(fixture.Evidence);
            try
            {
                await fixture.StartAsync().ConfigureAwait(false);
                return fixture;
            }
            catch
            {
                await fixture.CloseAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task<LifecycleCycle> RunAuthorizedCycleAsync(int cycle, LifecycleCycle? previous)
        {
            FakeOcr ocr = new();
            FakeTranslator translator = new();
            var registry = new TranslatorRegistry();
            registry.Register(translator);
            LoopTransport transport = new();
            var server = new JsonRpcServer();
            using CancellationTokenSource serverCts = new();
            Task serverTask = server.RunAsync(transport, serverCts.Token);
            HookSessionManager manager = CreateManager(_coreDirectory);
            PipelineHost host = new(ocr, registry, server, _coreErrors,
                sourceFactory: null, annotator: null, annotatorFps: 10,
                preparedHookFactory: manager.PrepareSourceAsync);
            _manager = manager;
            _host = host;
            _ocr = ocr;
            _translator = translator;
            _transport = transport;
            _serverCts = serverCts;
            _serverTask = serverTask;

            try
            {
                JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
                {
                    ["processId"] = _selected!.ProcessId,
                    ["hwnd"] = _selected.HwndHex
                }, CancellationToken.None).ConfigureAwait(false))!;
                string permit = authorized["permit"]!.GetValue<string>();
                JsonObject start = new()
                {
                    ["source"] = new JsonObject
                    {
                        ["kind"] = "hook",
                        ["processId"] = _selected.ProcessId,
                        ["hwnd"] = _selected.HwndHex,
                        ["permit"] = permit
                    },
                    ["translate"] = new JsonObject
                    {
                        ["provider"] = "fake-local-only",
                        ["src"] = "en",
                        ["dst"] = "vi"
                    },
                    ["ocrFps"] = 10,
                    ["captureFps"] = 10,
                    ["overlay"] = new JsonObject { ["cornerTicks"] = false }
                };
                await host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);

                HookControlEvidence? active = null;
                string? controlError = null;
                await WaitUntilAsync(() =>
                {
                    try
                    {
                        active = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                        return ocr.RealFrameCount >= 3
                            && ocr.Error is null
                            && ocr.AllExactBgra
                            && ocr.StrictSequences
                            && transport.HasTranslation("fake-vi:fixture")
                            && transport.HasCachePut("d3d11_fixture.exe", "fixture", "fake-vi:fixture")
                            && active.BackendState == 2
                            && active.TerminalStatus == 0;
                    }
                    catch (Exception ex)
                    {
                        controlError = ex.ToString();
                        return false;
                    }
                }, TimeSpan.FromSeconds(25), () => controlError ?? ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);

                HookControlEvidence activeControl = active ?? throw new InvalidDataException("Active control snapshot was not observed.");
                JsonObject activeModules = CaptureHookModuleEvidence();
                int cleanupErrorsBeforeStop = _cleanupErrors.Count;
                await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                HookControlEvidence stoppedControl = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                int framesAtStop = ocr.RealFrameCount;
                int notificationsAtStop = transport.NotificationCount;
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                HookControlEvidence observedControl = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                int framesAfterQuiet = ocr.RealFrameCount;
                int notificationsAfterQuiet = transport.NotificationCount;
                JsonObject stoppedModules = CaptureHookModuleEvidence();
                int cleanupErrorsAfterStop = _cleanupErrors.Count;

                bool generationIncreased = previous is null || activeControl.Generation > previous.Active.Generation;
                bool nonceChanged = previous is null || !activeControl.Nonce.SequenceEqual(previous.Active.Nonce);
                bool pidHwndUnchanged = activeControl.ProcessId == _selected.ProcessId
                    && activeControl.TargetHwnd == _selected.Hwnd
                    && stoppedControl.ProcessId == _selected.ProcessId
                    && stoppedControl.TargetHwnd == _selected.Hwnd
                    && observedControl.ProcessId == _selected.ProcessId
                    && observedControl.TargetHwnd == _selected.Hwnd;
                bool activeState = activeControl.BackendState == 2 && activeControl.TerminalStatus == 0;
                bool stoppedQuiet = IsQuiescent(stoppedControl) && IsQuiescent(observedControl);
                bool onlyHookModule = activeModules["count"]?.GetValue<int>() == 1
                    && stoppedModules["count"]?.GetValue<int>() == 1
                    && activeModules["present"]?.GetValue<bool>() == true
                    && stoppedModules["present"]?.GetValue<bool>() == true;
                bool noPostStopFrames = framesAtStop == framesAfterQuiet
                    && notificationsAtStop == notificationsAfterQuiet
                    && stoppedControl.LatestPublishedSequence == observedControl.LatestPublishedSequence;
                bool cleanupSucceeded = cleanupErrorsAfterStop == cleanupErrorsBeforeStop;

                var evidence = new LifecycleCycle
                {
                    Cycle = cycle,
                    Evidence = new JsonObject
                    {
                        ["cycle"] = cycle,
                        ["fixture_pid"] = _selected.ProcessId,
                        ["fixture_hwnd"] = _selected.HwndHex,
                        ["previous_generation"] = previous?.Active.Generation,
                        ["previous_nonce"] = previous is null ? null : Convert.ToHexString(previous.Active.Nonce),
                        ["active"] = activeControl.ToEvidence(),
                        ["stopped"] = stoppedControl.ToEvidence(),
                        ["after_quiet_period"] = observedControl.ToEvidence(),
                        ["generation_increased"] = generationIncreased,
                        ["nonce_changed"] = nonceChanged,
                        ["pid_hwnd_unchanged"] = pidHwndUnchanged,
                        ["active_backend_state"] = activeControl.BackendState,
                        ["active_terminal_status"] = activeControl.TerminalStatus,
                        ["stopped_quiescent"] = stoppedQuiet,
                        ["active_hook_module_present"] = activeModules["present"]?.GetValue<bool>(),
                        ["active_hook_module_count"] = activeModules["count"]?.GetValue<int>(),
                        ["active_hook_module_paths"] = activeModules["paths"]!.DeepClone(),
                        ["hook_module_present"] = stoppedModules["present"]?.GetValue<bool>(),
                        ["hook_module_count"] = stoppedModules["count"]?.GetValue<int>(),
                        ["hook_module_paths"] = stoppedModules["paths"]!.DeepClone(),
                        ["fake_ocr_frame_count_at_stop"] = framesAtStop,
                        ["fake_ocr_frame_count_after_quiet_period"] = framesAfterQuiet,
                        ["notification_count_at_stop"] = notificationsAtStop,
                        ["notification_count_after_quiet_period"] = notificationsAfterQuiet,
                        ["no_post_stop_frames"] = noPostStopFrames,
                        ["cleanup_errors_before_stop"] = cleanupErrorsBeforeStop,
                        ["cleanup_errors_after_stop"] = cleanupErrorsAfterStop,
                        ["cleanup_succeeded"] = cleanupSucceeded
                    },
                    Active = activeControl,
                    NoPostStopFrames = noPostStopFrames,
                    StopStartValid = pidHwndUnchanged && generationIncreased && nonceChanged
                        && activeState && stoppedQuiet && onlyHookModule && cleanupSucceeded
                };
                return evidence;
            }
            finally
            {
                await StopPipelineAsync().ConfigureAwait(false);
                serverCts.Dispose();
            }
        }

        private void RequireLifecycleAssertions()
        {
            bool cyclesValid = _lifecycleCycles.Count == _requestedRestartCycles
                && _lifecycleCycles.All(node => node!["pid_hwnd_unchanged"]?.GetValue<bool>() == true
                    && node["generation_increased"]?.GetValue<bool>() == true
                    && node["nonce_changed"]?.GetValue<bool>() == true
                    && node["active_backend_state"]?.GetValue<uint>() == 2
                    && node["active_terminal_status"]?.GetValue<uint>() == 0
                    && node["stopped_quiescent"]?.GetValue<bool>() == true
                    && node["active_hook_module_present"]?.GetValue<bool>() == true
                    && node["active_hook_module_count"]?.GetValue<int>() == 1
                    && node["hook_module_present"]?.GetValue<bool>() == true
                    && node["hook_module_count"]?.GetValue<int>() == 1
                    && node["cleanup_succeeded"]?.GetValue<bool>() == true);
            Require("lifecycle.stop_start_cycles", cyclesValid,
                new { requested_cycles = _requestedRestartCycles,
                    cycles = _lifecycleCycles.Select(node => (JsonNode?)node.DeepClone()).ToArray() });

            bool noPostStopFrames = _lifecycleCycles.All(node => node!["no_post_stop_frames"]?.GetValue<bool>() == true);
            Require("lifecycle.no_post_stop_frames", noPostStopFrames,
                new { cycles = _lifecycleCycles.Select(node => new
                {
                    cycle = node?["cycle"]?.GetValue<int>(),
                    frames_at_stop = node?["fake_ocr_frame_count_at_stop"]?.GetValue<int>(),
                    frames_after_quiet_period = node?["fake_ocr_frame_count_after_quiet_period"]?.GetValue<int>(),
                    notifications_at_stop = node?["notification_count_at_stop"]?.GetValue<int>(),
                    notifications_after_quiet_period = node?["notification_count_after_quiet_period"]?.GetValue<int>()
                }).ToArray() });

            JsonObject baseline = _resourceSamples.First();
            int baselineHandles = baseline["handle_count"]!.GetValue<int>();
            long baselineWorkingSet = baseline["working_set_bytes"]!.GetValue<long>();
            int maxHandles = _resourceSamples.Skip(1)
                .Select(sample => sample["handle_count"]?.GetValue<int>() ?? baselineHandles)
                .DefaultIfEmpty(baselineHandles).Max();
            long maxWorkingSet = _resourceSamples.Skip(1)
                .Select(sample => sample["working_set_bytes"]?.GetValue<long>() ?? baselineWorkingSet)
                .DefaultIfEmpty(baselineWorkingSet).Max();
            bool bounded = maxHandles - baselineHandles <= MaxHandleGrowth
                && maxWorkingSet - baselineWorkingSet <= MaxWorkingSetGrowthBytes;
            Require("lifecycle.bounded_resources", bounded,
                new { baseline_handles = baselineHandles, baseline_working_set_bytes = baselineWorkingSet,
                    max_handles = maxHandles, max_working_set_bytes = maxWorkingSet,
                    handle_growth = maxHandles - baselineHandles,
                    working_set_growth_bytes = maxWorkingSet - baselineWorkingSet,
                    handle_tolerance = MaxHandleGrowth, working_set_tolerance_bytes = MaxWorkingSetGrowthBytes,
                    samples = _resourceSamples.Select(node => (JsonNode?)node.DeepClone()).ToArray() });
        }

        private async Task RunExclusiveStimuliAsync()
        {
            const int resizeWidth = 1280;
            const int resizeHeight = 720;
            const int resizeAt = 500;
            int fixtureStartCalls = 0;
            int authorizeCalls = 0;
            int pipelineStartCalls = 0;

            if (_displayBefore.Width == resizeWidth && _displayBefore.Height == resizeHeight)
                Require("stimulus.resize", false, new
                {
                    reason = "The current desktop mode already equals the 1280x720 target, so a dimension-change stimulus cannot be proven.",
                    desktop = new { width = _displayBefore.Width, height = _displayBefore.Height },
                    target = new { width = resizeWidth, height = resizeHeight },
                    control_status_written_by_harness = false
                });

            await StopPipelineAsync().ConfigureAwait(false);
            await _selected!.CloseAsync().ConfigureAwait(false);
            _preStimulusNativeSelfCheckPassed = _selected.NativeSelfCheckPassed(_mode);
            fixtureStartCalls++;
            _selected = await StartFixtureAsync(
                "selected-stimulus", _mode, "bgra8",
                _displayBefore.Width, _displayBefore.Height,
                setFullscreen: true,
                resizeAt: resizeAt,
                resizeWidth: resizeWidth,
                resizeHeight: resizeHeight).ConfigureAwait(false);

            FakeOcr ocr = new();
            FakeTranslator translator = new();
            var registry = new TranslatorRegistry();
            registry.Register(translator);
            LoopTransport transport = new();
            var server = new JsonRpcServer();
            using CancellationTokenSource serverCts = new();
            Task serverTask = server.RunAsync(transport, serverCts.Token);
            HookSessionManager manager = CreateManager(_coreDirectory);
            PipelineHost host = new(ocr, registry, server, _coreErrors,
                sourceFactory: null, annotator: null, annotatorFps: 10,
                preparedHookFactory: manager.PrepareSourceAsync);
            _manager = manager;
            _host = host;
            _ocr = ocr;
            _translator = translator;
            _transport = transport;
            _serverCts = serverCts;
            _serverTask = serverTask;

            try
            {
                authorizeCalls++;
                JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
                {
                    ["processId"] = _selected.ProcessId,
                    ["hwnd"] = _selected.HwndHex
                }, CancellationToken.None).ConfigureAwait(false))!;
                string permit = authorized["permit"]!.GetValue<string>();
                JsonObject start = new()
                {
                    ["source"] = new JsonObject
                    {
                        ["kind"] = "hook",
                        ["processId"] = _selected.ProcessId,
                        ["hwnd"] = _selected.HwndHex,
                        ["permit"] = permit
                    },
                    ["translate"] = new JsonObject
                    {
                        ["provider"] = "fake-local-only",
                        ["src"] = "en",
                        ["dst"] = "vi"
                    },
                    ["ocrFps"] = 10,
                    ["captureFps"] = 10,
                    ["overlay"] = new JsonObject { ["cornerTicks"] = false }
                };
                pipelineStartCalls++;
                await host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);

                HookControlEvidence? active = null;
                string? controlError = null;
                await WaitUntilAsync(() =>
                {
                    try
                    {
                        active = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                        return ocr.RealFrameCount >= 3
                            && ocr.Error is null
                            && ocr.AllExactBgra
                            && ocr.StrictSequences
                            && transport.HasTranslation("fake-vi:fixture")
                            && transport.HasCachePut("d3d11_fixture.exe", "fixture", "fake-vi:fixture")
                            && active.BackendState == 2
                            && active.TerminalStatus == 0;
                    }
                    catch (Exception ex)
                    {
                        controlError = ex.ToString();
                        return false;
                    }
                }, TimeSpan.FromSeconds(25), () => controlError ?? ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);

                HookControlEvidence activeControl = active ?? throw new InvalidDataException("Active stimulus control snapshot was not observed.");
                JsonObject activeModules = CaptureHookModuleEvidence();
                bool initialSizeObserved = ocr.HasLeadingExactFrames(
                    _displayBefore.Width, _displayBefore.Height, 3);

                bool resizeExact = false;
                string? resizeReason = null;
                string? resizeTimeout = null;
                DateTime resizeDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (true)
                {
                    if (ocr.HasTrailingExactFrames(resizeWidth, resizeHeight, 3))
                    {
                        resizeExact = true;
                        break;
                    }
                    resizeReason = transport.StateReason;
                    if (IsTypedCaptureFailure(resizeReason))
                        break;
                    if (_selected.Process.HasExited)
                        break;
                    if (DateTime.UtcNow >= resizeDeadline)
                    {
                        resizeTimeout = "No exact 1280x720 transition observed within 30 seconds; a typed failure alone is not accepted as resize proof.";
                        break;
                    }
                    await Task.Delay(50).ConfigureAwait(false);
                }

                HookControlEvidence? resizeControl = null;
                string? resizeControlError = null;
                JsonObject? resizeModules = null;
                if (!_selected.Process.HasExited)
                {
                    try { resizeControl = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd); }
                    catch (Exception ex) { resizeControlError = ex.ToString(); }
                    try { resizeModules = CaptureHookModuleEvidence(); }
                    catch (Exception ex) { resizeControlError = (resizeControlError ?? string.Empty) + ex; }
                }

                // A smaller resize can reuse the existing frame map, so required_* remains
                // capacity; the exact captured frames prove the new back-buffer size.
                bool resizeActive = resizeControl is not null
                    && resizeControl.BackendState == 2
                    && resizeControl.TerminalStatus == 0
                    && resizeControl.FrameMapGeneration >= activeControl.FrameMapGeneration;
                bool resizeTransitionProven = initialSizeObserved
                    && resizeExact
                    && resizeActive
                    && resizeModules?["count"]?.GetValue<int>() == 1;
                bool resizePassed = !_selected.Process.HasExited
                    && ocr.Error is null
                    && resizeTransitionProven;
                Require("stimulus.resize", resizePassed, new
                {
                    stimulus = "repository fixture --resize-at 500 --resize-width 1280 --resize-height 720",
                    initial_desktop_mode = new { width = _displayBefore.Width, height = _displayBefore.Height },
                    initial_size_observed = initialSizeObserved,
                    exact_new_size = resizeExact,
                    resize_transition_proven = resizeTransitionProven,
                    typed_failure = resizeReason,
                    typed_failure_policy = "diagnostic only; exact-size transition required",
                    timeout = resizeTimeout,
                    process_alive = !_selected.Process.HasExited,
                    active_control = resizeControl?.ToEvidence(),
                    control_error = resizeControlError,
                    active_hook_module_count = activeModules["count"],
                    hook_module_count = resizeModules?["count"],
                    ocr_frames = ocr.RealFrameCount,
                    ocr_error = ocr.Error,
                    control_status_written_by_harness = false
                });

                HookControlEvidence resizeBaseline = resizeControl ?? activeControl;
                int framesBeforeAltTab = ocr.RealFrameCount;
                bool attached = NativeWindow.AttachCurrentInput(_decoy!.Hwnd);
                bool foregroundSet;
                try
                {
                    foregroundSet = NativeWindow.SetForegroundWindow(_decoy.Hwnd);
                }
                finally
                {
                    if (attached) NativeWindow.DetachCurrentInput(_decoy.Hwnd);
                }
                nint foregroundAfter = NativeWindow.GetForegroundWindow();
                bool foregroundChanged = foregroundSet && foregroundAfter == _decoy.Hwnd;
                await WaitUntilAsync(() =>
                    ocr.RealFrameCount >= framesBeforeAltTab + 3
                    && ocr.HasTrailingExactFrames(resizeWidth, resizeHeight, 3)
                    && ocr.Error is null
                    && transport.StateReason is null,
                    TimeSpan.FromSeconds(5), () => ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);

                HookControlEvidence afterAltTab = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                JsonObject afterAltModules = CaptureHookModuleEvidence();
                bool decoyAlive = !_decoy.Process.HasExited;
                bool decoyHookLoaded = decoyAlive && _decoy.Process.Modules.Cast<ProcessModule>()
                    .Any(module => string.Equals(module.ModuleName, "retran_hook.dll", StringComparison.OrdinalIgnoreCase));
                bool decoyControlExists = ControlMappingExists(_decoy.ProcessId);
                bool sameSession = afterAltTab.ProcessId == _selected.ProcessId
                    && afterAltTab.TargetHwnd == _selected.Hwnd
                    && afterAltTab.Generation == resizeBaseline.Generation
                    && afterAltTab.Nonce.SequenceEqual(resizeBaseline.Nonce)
                    && afterAltTab.BackendState == 2
                    && afterAltTab.TerminalStatus == 0;
                bool noSecondHookSession = afterAltModules["count"]?.GetValue<int>() == 1
                    && afterAltModules["present"]?.GetValue<bool>() == true
                    && decoyAlive && !decoyHookLoaded && !decoyControlExists;
                Require("stimulus.alt_tab",
                    foregroundChanged && sameSession && noSecondHookSession
                    && ocr.Error is null && transport.StateReason is null,
                    new
                    {
                        stimulus = "SetForegroundWindow(decoy HWND) with attached current input thread",
                        foreground_set_returned = foregroundSet,
                        foreground_hwnd = "0x" + foregroundAfter.ToString("X"),
                        decoy_hwnd = _decoy.HwndHex,
                        selected_alive = !_selected.Process.HasExited,
                        frames_before = framesBeforeAltTab,
                        frames_after = ocr.RealFrameCount,
                        session_before = resizeBaseline.ToEvidence(),
                        session_after = afterAltTab.ToEvidence(),
                        same_session = sameSession,
                        selected_hook_modules = afterAltModules,
                        decoy_alive = decoyAlive,
                        decoy_hook_loaded = decoyHookLoaded,
                        decoy_control_exists = decoyControlExists,
                        pipeline_reason = transport.StateReason,
                        control_status_written_by_harness = false
                    });

                HookControlEvidence beforeExit = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                JsonObject exitModules = CaptureHookModuleEvidence();
                int framesBeforeExit = ocr.RealFrameCount;
                await _selected.CloseAsync().ConfigureAwait(false);
                string? exitWaitError = null;
                try
                {
                    await WaitUntilAsync(() => transport.StateReason == "capture-error:hook-timeout",
                        TimeSpan.FromSeconds(5), () => transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    exitWaitError = ex.ToString();
                }

                bool typedProcessExit = transport.StateReason == "capture-error:hook-timeout"
                    && _coreErrors.ToString().Contains("authorized process exited.", StringComparison.Ordinal);
                bool cleanGameExit = _selected.Process.HasExited
                    && _selected.CleanupError is null
                    && _selected.Evidence["exit_code"]?.GetValue<int>() == 0
                    && _selected.NativeReportSummary?["status"]?.GetValue<string>() == "ok";
                bool noSecondAuthorizeOrStartInHarness = fixtureStartCalls == 1
                    && authorizeCalls == 1
                    && pipelineStartCalls == 1;
                bool noReinjection = exitModules["count"]?.GetValue<int>() == 1
                    && beforeExit.BackendState == 2
                    && beforeExit.TerminalStatus == 0
                    && noSecondAuthorizeOrStartInHarness;
                Require("lifecycle.game_exit",
                    typedProcessExit && cleanGameExit && noReinjection && exitWaitError is null,
                    new
                    {
                        stimulus = "CloseMainWindow on the selected fixture while its authorized hook session was active",
                        pipeline_reason = transport.StateReason,
                        core_stderr = _coreErrors.ToString(),
                        process_exited = _selected.Process.HasExited,
                        exit_code = _selected.Evidence["exit_code"],
                        cleanup = _selected.Evidence["cleanup"],
                        native_report_status = _selected.NativeReportSummary?["status"],
                        frames_before_exit = framesBeforeExit,
                        active_control = beforeExit.ToEvidence(),
                        hook_module_count_before_exit = exitModules["count"],
                        fixture_start_calls_in_stimulus_phase = fixtureStartCalls,
                        authorize_calls_in_stimulus_phase = authorizeCalls,
                        pipeline_start_calls_in_stimulus_phase = pipelineStartCalls,
                        no_second_authorize_or_start_in_harness = noSecondAuthorizeOrStartInHarness,
                        wait_error = exitWaitError,
                        control_status_written_by_harness = false
                    });
            }
            finally
            {
                await StopPipelineAsync().ConfigureAwait(false);
            }
        }

        private async Task RunCoreLossStimulusAsync()
        {
            string readyPath = Path.Combine(_directory, "core-host-ready.json");
            string errorPath = Path.Combine(_directory, "core-host-error.json");
            Fixture? fixture = null;
            Process? child = null;
            try
            {
                fixture = await StartFixtureAsync(
                    "core-loss", _mode, "bgra8",
                    _displayBefore.Width, _displayBefore.Height,
                    setFullscreen: true).ConfigureAwait(false);
                _selected = fixture;

                var start = new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath
                        ?? throw new InvalidOperationException("PowerShell host path is unavailable."),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string argument in new[]
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", _scriptPath,
                    "-Mode", "CoreHost",
                    "-CoreHostFixture", _fixturePath,
                    "-CoreHostCoreDirectory", _coreDirectory,
                    "-CoreHostEvidenceDirectory", _directory,
                    "-CoreHostProcessId", fixture.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-CoreHostHwnd", fixture.HwndHex
                })
                    start.ArgumentList.Add(argument);
                child = new Process { StartInfo = start };
                if (!child.Start())
                    throw new InvalidOperationException("Could not start the separate Core host process.");
                _coreHostProcessStarted = true;
                Task<string> stdout = child.StandardOutput.ReadToEndAsync();
                Task<string> stderr = child.StandardError.ReadToEndAsync();

                JsonObject? ready = null;
                string? readyFailure = null;
                DateTime readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (true)
                {
                    if (File.Exists(readyPath))
                    {
                        ready = JsonNode.Parse(File.ReadAllText(readyPath))!.AsObject();
                        break;
                    }
                    if (File.Exists(errorPath))
                    {
                        readyFailure = File.ReadAllText(errorPath);
                        break;
                    }
                    if (child.HasExited)
                    {
                        readyFailure = "Core host exited before ready with code " +
                            child.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".";
                        break;
                    }
                    if (DateTime.UtcNow >= readyDeadline)
                    {
                        readyFailure = "Core host did not write its ready evidence within 30 seconds.";
                        break;
                    }
                    await Task.Delay(100).ConfigureAwait(false);
                }
                if (ready is null || ready["status"]?.GetValue<string>() != "ready")
                    throw new InvalidDataException(readyFailure ?? "Core host ready evidence is invalid.");
                if (ready["pid"]?.GetValue<int>() != child.Id)
                    throw new InvalidDataException("Core host ready evidence has a different PID.");

                HookControlEvidence activeControl = HookControlEvidence.Read(fixture.ProcessId, fixture.Hwnd);
                JsonObject activeModules = CaptureHookModuleEvidence();
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                string stdoutTail = await stdout.ConfigureAwait(false);
                string stderrTail = await stderr.ConfigureAwait(false);

                HookControlEvidence? quiescentControl = null;
                string? quiescentError = null;
                try
                {
                    await WaitUntilAsync(() =>
                    {
                        try
                        {
                            quiescentControl = HookControlEvidence.Read(fixture.ProcessId, fixture.Hwnd);
                            return IsQuiescent(quiescentControl);
                        }
                        catch (Exception ex)
                        {
                            quiescentError = ex.ToString();
                            return false;
                        }
                    }, TimeSpan.FromSeconds(10), () => quiescentError ?? "control mapping disappeared").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    quiescentError = ex.ToString();
                }

                HookControlEvidence stoppedControl = quiescentControl
                    ?? throw new InvalidDataException(quiescentError ?? "Core-loss control state was not observed.");
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                HookControlEvidence observedControl = HookControlEvidence.Read(fixture.ProcessId, fixture.Hwnd);
                JsonObject stoppedModules = CaptureHookModuleEvidence();

                bool sameSession = activeControl.ProcessId == fixture.ProcessId
                    && activeControl.TargetHwnd == fixture.Hwnd
                    && stoppedControl.ProcessId == fixture.ProcessId
                    && stoppedControl.TargetHwnd == fixture.Hwnd
                    && observedControl.ProcessId == fixture.ProcessId
                    && observedControl.TargetHwnd == fixture.Hwnd
                    && stoppedControl.Generation == activeControl.Generation
                    && stoppedControl.Nonce.SequenceEqual(activeControl.Nonce)
                    && observedControl.Generation == stoppedControl.Generation
                    && observedControl.Nonce.SequenceEqual(stoppedControl.Nonce);
                bool dormant = stoppedControl.RequestedState == 0
                    && stoppedControl.BackendState == 4
                    && stoppedControl.TerminalStatus == 0
                    && IsQuiescent(observedControl);
                bool noNewFrames = stoppedControl.LatestPublishedSequence == observedControl.LatestPublishedSequence;
                bool fixtureAlive = !fixture.Process.HasExited;
                bool oneHookModule = activeModules["count"]?.GetValue<int>() == 1
                    && activeModules["present"]?.GetValue<bool>() == true
                    && stoppedModules["count"]?.GetValue<int>() == 1
                    && stoppedModules["present"]?.GetValue<bool>() == true;
                bool childExited = child.HasExited;
                Require("lifecycle.core_loss",
                    sameSession && dormant && noNewFrames && fixtureAlive && oneHookModule && childExited,
                    new
                    {
                        stimulus = "Kill the separate Core host process while its authorized fixture and injected hook remain alive",
                        core_host_pid = child.Id,
                        core_host_exit_code = (int?)child.ExitCode,
                        core_host_ready = ready.DeepClone(),
                        active_control = activeControl.ToEvidence(),
                        stopped_control = stoppedControl.ToEvidence(),
                        observed_control = observedControl.ToEvidence(),
                        same_session = sameSession,
                        dormant_without_terminal = dormant,
                        no_new_frames = noNewFrames,
                        fixture_alive = fixtureAlive,
                        hook_modules = stoppedModules.DeepClone(),
                        child_exited = childExited,
                        core_host_stdout = stdoutTail,
                        core_host_stderr = stderrTail,
                        control_status_written_by_harness = false
                    });
            }
            finally
            {
                if (child is { HasExited: false })
                {
                    try { child.Kill(entireProcessTree: true); }
                    catch (Exception ex) { _cleanupErrors.Add("Core host kill: " + ex.Message); }
                }
                if (fixture is not null)
                {
                    try { await fixture.CloseAsync().ConfigureAwait(false); }
                    catch (Exception ex) { _cleanupErrors.Add("Core-loss fixture: " + ex.Message); }
                }
            }
        }

        private async Task RunReadbackStallStimulusAsync()
        {
            const int stallDelayMs = 500;
            const int stallCount = 3;
            await StopPipelineAsync().ConfigureAwait(false);
            _selected = await StartFixtureAsync(
                "readback-stall", _mode, "bgra8",
                _displayBefore.Width, _displayBefore.Height,
                setFullscreen: true,
                readbackStallDelayMs: stallDelayMs,
                readbackStallCount: stallCount).ConfigureAwait(false);

            FakeOcr ocr = new();
            FakeTranslator translator = new();
            var registry = new TranslatorRegistry();
            registry.Register(translator);
            LoopTransport transport = new();
            var server = new JsonRpcServer();
            using CancellationTokenSource serverCts = new();
            Task serverTask = server.RunAsync(transport, serverCts.Token);
            HookSessionManager manager = CreateManager(_coreDirectory);
            PipelineHost host = new(ocr, registry, server, _coreErrors,
                sourceFactory: null, annotator: null, annotatorFps: 10,
                preparedHookFactory: manager.PrepareSourceAsync);
            _manager = manager;
            _host = host;
            _ocr = ocr;
            _translator = translator;
            _transport = transport;
            _serverCts = serverCts;
            _serverTask = serverTask;

            try
            {
                JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
                {
                    ["processId"] = _selected.ProcessId,
                    ["hwnd"] = _selected.HwndHex
                }, CancellationToken.None).ConfigureAwait(false))!;
                string permit = authorized["permit"]!.GetValue<string>();
                JsonObject start = new()
                {
                    ["source"] = new JsonObject
                    {
                        ["kind"] = "hook",
                        ["processId"] = _selected.ProcessId,
                        ["hwnd"] = _selected.HwndHex,
                        ["permit"] = permit
                    },
                    ["translate"] = new JsonObject
                    {
                        ["provider"] = "fake-local-only",
                        ["src"] = "en",
                        ["dst"] = "vi"
                    },
                    ["ocrFps"] = 10,
                    ["captureFps"] = 10,
                    ["overlay"] = new JsonObject { ["cornerTicks"] = false }
                };
                await host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);

                HookControlEvidence? firstCompletion = null;
                string? controlError = null;
                await WaitUntilAsync(() =>
                {
                    try
                    {
                        firstCompletion = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                        return firstCompletion.BackendState == 2
                            && firstCompletion.TerminalStatus == 0
                            && firstCompletion.CompletedReadbacks >= 1
                            && ocr.Error is null;
                    }
                    catch (Exception ex)
                    {
                        controlError = ex.ToString();
                        return false;
                    }
                }, TimeSpan.FromSeconds(25), () => controlError ?? ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);
                HookControlEvidence stallBaseline = firstCompletion
                    ?? throw new InvalidDataException("Readback-stall baseline was not observed.");

                ulong completedBeforeWait = stallBaseline.CompletedReadbacks;
                long waitStarted = Stopwatch.GetTimestamp();
                await WaitUntilAsync(() =>
                {
                    HookControlEvidence current = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                    return current.CompletedReadbacks > completedBeforeWait;
                }, TimeSpan.FromSeconds(3), () => ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);
                double completionLatencyMs = (Stopwatch.GetTimestamp() - waitStarted)
                    * 1000.0 / Stopwatch.Frequency;

                int framesBeforeRecovery = ocr.RealFrameCount;
                await WaitUntilAsync(() =>
                    ocr.RealFrameCount >= framesBeforeRecovery + 3
                    && ocr.HasTrailingExactFrames(_selected.Width, _selected.Height, 3)
                    && ocr.Error is null
                    && transport.StateReason is null,
                    TimeSpan.FromSeconds(10), () => ocr.Error ?? transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);
                HookControlEvidence afterStall = HookControlEvidence.Read(_selected.ProcessId, _selected.Hwnd);
                JsonObject modules = CaptureHookModuleEvidence();

                bool stallProven = completionLatencyMs >= stallDelayMs * 0.7;
                bool recovered = afterStall.BackendState == 2
                    && afterStall.TerminalStatus == 0
                    && afterStall.ProcessId == _selected.ProcessId
                    && afterStall.TargetHwnd == _selected.Hwnd
                    && afterStall.Generation == stallBaseline.Generation
                    && afterStall.Nonce.SequenceEqual(stallBaseline.Nonce)
                    && ocr.Error is null
                    && transport.StateReason is null
                    && ocr.HasTrailingExactFrames(_selected.Width, _selected.Height, 3);
                bool oneHookModule = modules["count"]?.GetValue<int>() == 1
                    && modules["present"]?.GetValue<bool>() == true;
                Require("lifecycle.readback_stall",
                    stallProven && recovered && oneHookModule && !_selected.Process.HasExited,
                    new
                    {
                        stimulus = "bounded test-only delay immediately before the real ID3D11DeviceContext::Map call",
                        configured_delay_ms = stallDelayMs,
                        configured_count = stallCount,
                        baseline_control = stallBaseline.ToEvidence(),
                        observed_completion_latency_ms = completionLatencyMs,
                        stall_proven = stallProven,
                        after_control = afterStall.ToEvidence(),
                        recovered,
                        fixture_alive = !_selected.Process.HasExited,
                        hook_modules = modules.DeepClone(),
                        ocr_frames = ocr.RealFrameCount,
                        ocr_error = ocr.Error,
                        pipeline_reason = transport.StateReason,
                        control_status_written_by_harness = false
                    });
            }
            finally
            {
                await StopPipelineAsync().ConfigureAwait(false);
            }
        }

        private static bool IsTypedCaptureFailure(string? reason)
            => reason is
                "capture-error:device-lost" or
                "capture-error:protocol-error" or
                "capture-error:hook-timeout" or
                "capture-error:backend-panic" or
                "capture-error:unsupported-format" or
                "capture-error:injection-failed" or
                "capture-error:consent-denied";

        private static JsonObject? UnrunDetails(string name) => name switch
        {
            "lifecycle.core_loss" or "lifecycle.readback_stall" => new JsonObject
            {
                ["reason"] = "The faithful live stimulus was not reached because an earlier acceptance step stopped the run.",
                ["control_status_written_by_harness"] = false
            },
            _ => null
        };

        private JsonObject AddResourceSample(string phase)
        {
            Process process = _selected!.Process;
            process.Refresh();
            JsonObject sample = new()
            {
                ["phase"] = phase,
                ["timestamp_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["pid"] = process.Id,
                ["handle_count"] = process.HandleCount,
                ["working_set_bytes"] = process.WorkingSet64
            };
            _resourceSamples.Add(sample);
            return sample;
        }

        private JsonObject CaptureHookModuleEvidence()
        {
            ProcessModule[] modules = _selected!.Process.Modules.Cast<ProcessModule>().ToArray();
            string[] hookModules = modules
                .Where(module => string.Equals(module.ModuleName, "retran_hook.dll", StringComparison.OrdinalIgnoreCase))
                .Select(module => module.FileName)
                .ToArray();
            return new JsonObject
            {
                ["present"] = hookModules.Length > 0,
                ["count"] = hookModules.Length,
                ["paths"] = new JsonArray(hookModules.Select(path => (JsonNode?)path).ToArray())
            };
        }

        private static bool IsQuiescent(HookControlEvidence control)
            => control.BackendState is 4 or 5 || control.TerminalStatus != 0;

        private async Task ProveUnsupportedFormatAsync()
        {
            var errors = new StringWriter();
            var ocr = new FakeOcr();
            var translator = new FakeTranslator();
            var transport = new LoopTransport();
            HookSessionManager? manager = null;
            PipelineHost? host = null;
            CancellationTokenSource? serverCts = null;
            Task? serverTask = null;
            string? reason = null;
            try
            {
                _unsupported = await StartFixtureAsync("unsupported", "windowed", "r10g10b10a2").ConfigureAwait(false);
                manager = CreateManager(_coreDirectory);
                var registry = new TranslatorRegistry();
                registry.Register(translator);
                var server = new JsonRpcServer();
                serverCts = new CancellationTokenSource();
                serverTask = server.RunAsync(transport, serverCts.Token);
                host = new PipelineHost(ocr, registry, server, errors,
                    sourceFactory: null, annotator: null, annotatorFps: 10,
                    preparedHookFactory: manager.PrepareSourceAsync);
                JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
                {
                    ["processId"] = _unsupported.ProcessId,
                    ["hwnd"] = _unsupported.HwndHex
                }, CancellationToken.None).ConfigureAwait(false))!;
                JsonObject start = new()
                {
                    ["source"] = new JsonObject
                    {
                        ["kind"] = "hook",
                        ["processId"] = _unsupported.ProcessId,
                        ["hwnd"] = _unsupported.HwndHex,
                        ["permit"] = authorized["permit"]!.GetValue<string>()
                    },
                    ["translate"] = new JsonObject
                    {
                        ["provider"] = "fake-local-only",
                        ["src"] = "en",
                        ["dst"] = "vi"
                    },
                    ["ocrFps"] = 10,
                    ["captureFps"] = 10
                };
                await host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);
                await WaitUntilAsync(() => transport.StateReason == "capture-error:unsupported-format",
                    TimeSpan.FromSeconds(10), () => errors.ToString()).ConfigureAwait(false);
                reason = transport.StateReason;
            }
            finally
            {
                if (host is not null)
                {
                    try { await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
                    catch (Exception ex) { _cleanupErrors.Add("Unsupported PipelineHost: " + ex.Message); }
                }
                transport.Close();
                serverCts?.Cancel();
                if (serverTask is not null)
                {
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                    catch (Exception ex) { _cleanupErrors.Add("Unsupported JsonRpcServer: " + ex.Message); }
                }
                if (manager is not null)
                {
                    try { manager.Dispose(); }
                    catch (Exception ex) { _cleanupErrors.Add("Unsupported HookSessionManager: " + ex.Message); }
                }
                if (_unsupported is not null) await _unsupported.CloseAsync().ConfigureAwait(false);
                var indented = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(Path.Combine(_directory, "unsupported-notifications.json"),
                    transport.Evidence.ToJsonString(indented));
                File.WriteAllText(Path.Combine(_directory, "unsupported-frames.json"),
                    ocr.Evidence.ToJsonString(indented));
                File.WriteAllText(Path.Combine(_directory, "unsupported-core-stderr.log"), errors.ToString());
            }

            bool nativeOk = _unsupported.NativeFormatSelfCheckPassed("windowed", "R10G10B10A2_UNORM");
            Require("capture.unsupported_format_typed_reason",
                reason == "capture-error:unsupported-format" && nativeOk
                && _unsupported.Format == "R10G10B10A2_UNORM"
                && _unsupported.SwapEffect == "FLIP_DISCARD" && _cleanupErrors.Count == 0,
                new { reason, stimulus = "separate startup --format r10g10b10a2 fixture; production swapchain descriptor detection",
                    actualUnsupportedBackBuffer = true, controlStatusWrittenByHarness = false,
                    format = _unsupported.Format, nativeReport = _unsupported.NativeReportSummary,
                    ocrFramesDelivered = ocr.RealFrameCount });
        }

        private async Task StopPipelineAsync()
        {
            if (_host is not null)
            {
                try { await _host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
                catch (Exception ex) { _cleanupErrors.Add("PipelineHost: " + ex.Message); }
                finally { _host = null; }
            }
            if (_transport is not null) _transport.Close();
            if (_serverCts is not null)
            {
                _serverCts.Cancel();
                _serverCts = null;
            }
            if (_serverTask is not null)
            {
                try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (Exception ex) { _cleanupErrors.Add("JsonRpcServer: " + ex.Message); }
                finally { _serverTask = null; }
            }
            if (_manager is not null)
            {
                try { _manager.Dispose(); }
                catch (Exception ex) { _cleanupErrors.Add("HookSessionManager: " + ex.Message); }
                finally { _manager = null; }
            }
        }

        private async Task CleanupAsync()
        {
            await StopPipelineAsync().ConfigureAwait(false);
            if (_selected is not null) await _selected.CloseAsync().ConfigureAwait(false);
            if (_decoy is not null) await _decoy.CloseAsync().ConfigureAwait(false);
            if (_unsupported is not null) await _unsupported.CloseAsync().ConfigureAwait(false);

            bool preStimulusNativeOk = _mode != "exclusive" || _preStimulusNativeSelfCheckPassed;
            bool nativeOk = preStimulusNativeOk
                && _selected?.NativeSelfCheckPassed(_mode) == true
                && _decoy?.NativeSelfCheckPassed(_mode == "exclusive" ? "windowed" : _mode) == true;
            Record("fixture.native_self_check", nativeOk,
                new { pre_stimulus_selected = _preStimulusNativeSelfCheckPassed,
                    selected = _selected?.NativeReportSummary, decoy = _decoy?.NativeReportSummary });

            DisplaySnapshot after = DisplaySnapshot.Capture();
            bool displayRestored = _displayBefore.Matches(after);
            string? displayRestoreResult = null;
            if (!displayRestored)
            {
                displayRestoreResult = _displayBefore.Restore();
                after = DisplaySnapshot.Capture();
                displayRestored = _displayBefore.Matches(after);
            }
            bool fixturesStopped = (_selected is null || _selected.Process.HasExited)
                && (_decoy is null || _decoy.Process.HasExited)
                && (_unsupported is null || _unsupported.Process.HasExited);
            foreach (Fixture? fixture in new[] { _selected, _decoy, _unsupported })
            {
                if (fixture?.CleanupError is string error) _cleanupErrors.Add(fixture.Role + ": " + error);
            }
            Record("cleanup.processes_display", fixturesStopped && displayRestored && _cleanupErrors.Count == 0,
                new { fixturesStopped, displayRestored, displayRestoreResult,
                    displayBefore = _displayBefore.Evidence, displayAfter = after.Evidence,
                    coreProcessStarted = _coreHostProcessStarted, errors = _cleanupErrors });
        }

        private void FinalizeEvidence()
        {
            bool noHarnessError = !_summary.ContainsKey("harness_error");
            bool allExecutedPassed = _assertions
                .Where(node => node?["status"]?.GetValue<string>() != "unrun")
                .All(node => node?["status"]?.GetValue<string>() == "pass");
            bool hasUnrun = _assertions
                .Any(node => node?["status"]?.GetValue<string>() == "unrun");
            bool complete = noHarnessError && allExecutedPassed && !hasUnrun;
            _summary["schema_version"] = 1;
            _summary["status"] = complete ? "PASS"
                : noHarnessError && allExecutedPassed ? "INCOMPLETE" : "FAIL";
            _summary["t031_complete"] = complete;
            _summary["mode"] = _mode;
            _summary["requested_restart_cycles"] = _requestedRestartCycles;
            _summary["requested_swap_effect"] = _requestedSwapEffect;
            _summary["exclusive_proof"] = _mode == "exclusive"
                && _selected?.Mode == "exclusive" && _selected.NativeSelfCheckPassed("exclusive") == true;
            _summary["fixture"] = _fixturePath;
            _summary["fixture_sha256"] = _fixtureHash;
            _summary["environment"] = new JsonObject
            {
                ["operating_system"] = RuntimeInformation.OSDescription,
                ["os_architecture"] = RuntimeInformation.OSArchitecture.ToString(),
                ["process_architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
                ["dotnet_version"] = Environment.Version.ToString()
            };
            _summary["core_assembly_directory"] = _coreDirectory;
            _summary["core_process_started"] = _coreHostProcessStarted;
            _summary["ocr_provider"] = "in-memory fake reading the real OCR shared-memory frame";
            _summary["translator_provider"] = "in-memory fake-local-only";
            _summary["unsupported_format_stimulus"] = "real R10G10B10A2_UNORM back buffer from a separate startup-only windowed fixture; no control-status write";
            _summary["assertions"] = _assertions.DeepClone();
            _summary["processes"] = _processes.DeepClone();
            _summary["unrun"] = new JsonArray(_assertions
                .Where(node => node?["status"]?.GetValue<string>() == "unrun")
                .Select(node => (JsonNode?)node?["name"]?.GetValue<string>()).ToArray());
            _summary["evidence_directory"] = _directory;

            var indented = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(_directory, "assertions.json"), _assertions.ToJsonString(indented));
            File.WriteAllText(Path.Combine(_directory, "processes.json"), _processes.ToJsonString(indented));
            if (_mode == "exclusive")
            {
                File.WriteAllText(Path.Combine(_directory, "lifecycle-cycles.json"),
                    new JsonArray(_lifecycleCycles.Select(node => (JsonNode?)node.DeepClone()).ToArray()).ToJsonString(indented));
                File.WriteAllText(Path.Combine(_directory, "resource-samples.json"),
                    new JsonArray(_resourceSamples.Select(node => (JsonNode?)node.DeepClone()).ToArray()).ToJsonString(indented));
            }
            File.WriteAllText(Path.Combine(_directory, "core-stderr.log"), _coreErrors.ToString());
            if (_ocr is not null)
                File.WriteAllText(Path.Combine(_directory, "frames.json"), _ocr.Evidence.ToJsonString(indented));
            if (_transport is not null)
                File.WriteAllText(Path.Combine(_directory, "notifications.json"), _transport.Evidence.ToJsonString(indented));
        }

        private void Require(string name, bool condition, object? details)
        {
            Record(name, condition, details);
            if (!condition) throw new InvalidDataException("Acceptance assertion failed: " + name);
        }

        private void Record(string name, bool passed, object? details)
        {
            JsonObject assertion = _assertions.Single(node => node?["name"]?.GetValue<string>() == name)!.AsObject();
            assertion["status"] = passed ? "pass" : "fail";
            assertion["timestamp_utc"] = DateTimeOffset.UtcNow.ToString("O");
            assertion["details"] = details is null ? null : JsonNode.Parse(JsonSerializer.Serialize(details));
        }

        internal static HookSessionManager CreateManager(string coreDirectory)
        {
            Assembly assembly = typeof(HookSessionManager).Assembly;
            object inspector = Activator.CreateInstance(
                assembly.GetType("ReTran.Core.Capture.Hook.HookProcessInspector", true)!, true)!;
            object api = Activator.CreateInstance(
                assembly.GetType("ReTran.Core.Capture.Hook.Win32HookInjectionApi", true)!, true)!;
            object injector = Activator.CreateInstance(
                assembly.GetType("ReTran.Core.Capture.Hook.ProcessInjector", true)!,
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { api, (object)coreDirectory, TimeSpan.FromSeconds(10) }, null)!;
            return (HookSessionManager)Activator.CreateInstance(typeof(HookSessionManager),
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { inspector, injector, (object)TimeProvider.System }, null)!;
        }

        private static bool ControlMappingExists(int pid)
        {
            try
            {
                using MemoryMappedFile mapping = MemoryMappedFile.OpenExisting(
                    $@"Local\ReTran.Hook.Control.V1.{pid}", MemoryMappedFileRights.Read);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        internal static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> diagnostics)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Acceptance wait timed out. " + diagnostics());
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    internal sealed class CoreHostRun
    {
        private readonly string _coreDirectory;
        private readonly string _evidenceDirectory;
        private readonly int _processId;
        private readonly nint _hwnd;
        private readonly string _readyPath;
        private readonly string _errorPath;

        public CoreHostRun(
            string fixturePath, string coreDirectory, string evidenceDirectory,
            int processId, string hwnd)
        {
            _ = Path.GetFullPath(fixturePath);
            _coreDirectory = Path.GetFullPath(coreDirectory);
            _evidenceDirectory = Path.GetFullPath(evidenceDirectory);
            _processId = processId;
            _hwnd = checked((nint)Convert.ToInt64(hwnd, 16));
            _readyPath = Path.Combine(_evidenceDirectory, "core-host-ready.json");
            _errorPath = Path.Combine(_evidenceDirectory, "core-host-error.json");
        }

        public async Task<int> ExecuteAsync()
        {
            Directory.CreateDirectory(_evidenceDirectory);
            FakeOcr ocr = new();
            FakeTranslator translator = new();
            var registry = new TranslatorRegistry();
            registry.Register(translator);
            LoopTransport transport = new();
            var server = new JsonRpcServer();
            using CancellationTokenSource serverCts = new();
            HookSessionManager? manager = null;
            PipelineHost? host = null;
            Task? serverTask = null;
            try
            {
                manager = AcceptanceRun.CreateManager(_coreDirectory);
                host = new PipelineHost(ocr, registry, server, Console.Error,
                    sourceFactory: null, annotator: null, annotatorFps: 10,
                    preparedHookFactory: manager.PrepareSourceAsync);
                serverTask = server.RunAsync(transport, serverCts.Token);
                JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
                {
                    ["processId"] = _processId,
                    ["hwnd"] = "0x" + _hwnd.ToString("X")
                }, CancellationToken.None).ConfigureAwait(false))!;
                string permit = authorized["permit"]!.GetValue<string>();
                JsonObject start = new()
                {
                    ["source"] = new JsonObject
                    {
                        ["kind"] = "hook",
                        ["processId"] = _processId,
                        ["hwnd"] = "0x" + _hwnd.ToString("X"),
                        ["permit"] = permit
                    },
                    ["translate"] = new JsonObject
                    {
                        ["provider"] = "fake-local-only",
                        ["src"] = "en",
                        ["dst"] = "vi"
                    },
                    ["ocrFps"] = 10,
                    ["captureFps"] = 10,
                    ["overlay"] = new JsonObject { ["cornerTicks"] = false }
                };
                await host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);

                HookControlEvidence? active = null;
                string? controlError = null;
                await AcceptanceRun.WaitUntilAsync(() =>
                {
                    try
                    {
                        active = HookControlEvidence.Read(_processId, _hwnd);
                        return ocr.RealFrameCount >= 3
                            && ocr.Error is null
                            && ocr.AllExactBgra
                            && ocr.StrictSequences
                            && transport.HasTranslation("fake-vi:fixture")
                            && transport.HasCachePut("d3d11_fixture.exe", "fixture", "fake-vi:fixture")
                            && active.BackendState == 2
                            && active.TerminalStatus == 0;
                    }
                    catch (Exception ex)
                    {
                        controlError = ex.ToString();
                        return false;
                    }
                }, TimeSpan.FromSeconds(25), () => controlError ?? ocr.Error ?? transport.StateReason ?? "Core host pipeline did not become active.").ConfigureAwait(false);
                HookControlEvidence control = active
                    ?? throw new InvalidDataException("Core host did not observe an active hook session.");
                WriteJsonAtomic(_readyPath, new JsonObject
                {
                    ["status"] = "ready",
                    ["pid"] = Environment.ProcessId,
                    ["target_process_id"] = _processId,
                    ["target_hwnd"] = "0x" + _hwnd.ToString("X"),
                    ["started_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["fake_ocr_frame_count"] = ocr.RealFrameCount,
                    ["fake_translator_calls"] = translator.CallCount,
                    ["control"] = control.ToEvidence()
                });

                // The parent deliberately kills this process. Do not stop the session first.
                await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    WriteJsonAtomic(_errorPath, new JsonObject
                    {
                        ["status"] = "error",
                        ["pid"] = Environment.ProcessId,
                        ["error"] = ex.ToString()
                    });
                }
                catch
                {
                    // The process exit code and redirected stderr are the fallback evidence.
                }
                return 1;
            }
            finally
            {
                try
                {
                    if (host is not null)
                        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                catch (Exception ex) { Console.Error.WriteLine("Core host pipeline cleanup: " + ex); }
                transport.Close();
                serverCts.Cancel();
                if (serverTask is not null)
                {
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                    catch (Exception ex) { Console.Error.WriteLine("Core host server cleanup: " + ex); }
                }
                manager?.Dispose();
            }
        }

        private static void WriteJsonAtomic(string path, JsonObject value)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
    }

    internal sealed class LifecycleCycle
    {
        public int Cycle { get; init; }
        public JsonObject Evidence { get; init; } = new();
        public HookControlEvidence Active { get; init; } = null!;
        public bool NoPostStopFrames { get; init; }
        public bool StopStartValid { get; init; }
    }

    internal sealed class HookControlEvidence
    {
        private const int ControlBytes = 256;

        private HookControlEvidence(
            int processId, nint targetHwnd, uint requestedState, ulong generation, byte[] nonce,
            uint backendState, uint terminalStatus, uint requiredWidth, uint requiredHeight,
            int lastErrorHResult, ulong frameMapGeneration, ulong latestPublishedSequence,
            ulong completedReadbacks)
        {
            ProcessId = processId;
            TargetHwnd = targetHwnd;
            RequestedState = requestedState;
            Generation = generation;
            Nonce = nonce;
            BackendState = backendState;
            TerminalStatus = terminalStatus;
            RequiredWidth = requiredWidth;
            RequiredHeight = requiredHeight;
            LastErrorHResult = lastErrorHResult;
            FrameMapGeneration = frameMapGeneration;
            LatestPublishedSequence = latestPublishedSequence;
            CompletedReadbacks = completedReadbacks;
        }

        public int ProcessId { get; }
        public nint TargetHwnd { get; }
        public uint RequestedState { get; }
        public ulong Generation { get; }
        public byte[] Nonce { get; }
        public uint BackendState { get; }
        public uint TerminalStatus { get; }
        public uint RequiredWidth { get; }
        public uint RequiredHeight { get; }
        public int LastErrorHResult { get; }
        public ulong FrameMapGeneration { get; }
        public ulong LatestPublishedSequence { get; }
        public ulong CompletedReadbacks { get; }

        public static HookControlEvidence Read(int processId, nint expectedHwnd)
        {
            using MemoryMappedFile mapping = MemoryMappedFile.OpenExisting(
                $@"Local\ReTran.Hook.Control.V1.{processId}", MemoryMappedFileRights.Read);
            using MemoryMappedViewAccessor view = mapping.CreateViewAccessor(
                0, ControlBytes, MemoryMappedFileAccess.Read);
            byte[] bytes = new byte[ControlBytes];
            int read = view.ReadArray(0, bytes, 0, bytes.Length);
            if (read != bytes.Length)
                throw new InvalidDataException($"Short control mapping read: {read}/{bytes.Length}.");
            if (!bytes.AsSpan(0, 8).SequenceEqual("RTHKCTL1"u8))
                throw new InvalidDataException("Control mapping magic is invalid.");
            if (ReadU32(bytes, 8) != 1 || ReadU32(bytes, 12) != ControlBytes)
                throw new InvalidDataException("Control mapping version or size is invalid.");
            int mappedPid = unchecked((int)ReadU32(bytes, 16));
            if (mappedPid != processId)
                throw new InvalidDataException($"Control mapping PID is {mappedPid}, expected {processId}.");
            nint targetHwnd = checked((nint)ReadInt64(bytes, 24));
            if (targetHwnd != expectedHwnd)
                throw new InvalidDataException($"Control mapping HWND is 0x{targetHwnd:X}, expected 0x{expectedHwnd:X}.");
            uint requestedState = ReadU32(bytes, 20);
            ulong generation = ReadU64(bytes, 32);
            byte[] nonce = bytes.AsSpan(40, 16).ToArray();
            uint backendState = ReadU32(bytes, 64);
            uint terminalStatus = ReadU32(bytes, 68);
            uint requiredWidth = ReadU32(bytes, 72);
            uint requiredHeight = ReadU32(bytes, 76);
            int lastErrorHResult = unchecked((int)ReadU32(bytes, 104));
            ulong frameMapGeneration = ReadU64(bytes, 80);
            ulong latestPublishedSequence = ReadU64(bytes, 112);
            ulong completedReadbacks = ReadU64(bytes, 136);
            if (requestedState > 2 || backendState > 5 || terminalStatus > 7)
                throw new InvalidDataException("Control mapping contains an invalid state enum.");
            if (generation == 0 || nonce.All(value => value == 0))
                throw new InvalidDataException("Control mapping session identity is invalid.");
            if (bytes.AsSpan(184, 72).IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Control mapping reserved bytes are not zero.");
            return new HookControlEvidence(
                processId, targetHwnd, requestedState, generation, nonce,
                backendState, terminalStatus, requiredWidth, requiredHeight,
                lastErrorHResult, frameMapGeneration, latestPublishedSequence, completedReadbacks);
        }

        public JsonObject ToEvidence() => new()
        {
            ["process_id"] = ProcessId,
            ["target_hwnd"] = "0x" + TargetHwnd.ToString("X"),
            ["requested_state"] = RequestedState,
            ["generation"] = Generation,
            ["nonce"] = Convert.ToHexString(Nonce),
            ["backend_state"] = BackendState,
            ["terminal_status"] = TerminalStatus,
            ["required_width"] = RequiredWidth,
            ["required_height"] = RequiredHeight,
            ["last_error_hresult"] = "0x" + LastErrorHResult.ToString("X8"),
            ["frame_map_generation"] = FrameMapGeneration,
            ["latest_published_sequence"] = LatestPublishedSequence,
            ["completed_readbacks"] = CompletedReadbacks,
            ["control_mapping_valid"] = true
        };

        private static uint ReadU32(byte[] bytes, int offset) => BitConverter.ToUInt32(bytes, offset);
        private static long ReadInt64(byte[] bytes, int offset) => BitConverter.ToInt64(bytes, offset);
        private static ulong ReadU64(byte[] bytes, int offset) => BitConverter.ToUInt64(bytes, offset);
    }

    internal sealed class Fixture
    {
        private readonly string _executable;
        private readonly string _reportPath;
        private Task<string>? _stdoutTail;
        private Task<string>? _stderr;
        private bool _started;
        private bool _closeCompleted;

        public Fixture(
            string executable, string role, string mode, string format, int width, int height, string directory,
            bool setFullscreen, string requestedSwapEffect,
            int? resizeAt = null, int resizeWidth = 0, int resizeHeight = 0,
            int readbackStallDelayMs = 0, int readbackStallCount = 0)
        {
            _executable = executable;
            Role = role;
            Mode = mode;
            SetFullscreen = setFullscreen;
            RequestedFormat = format;
            RequestedSwapEffect = requestedSwapEffect;
            ResizeAt = resizeAt;
            ResizeWidth = resizeWidth;
            ResizeHeight = resizeHeight;
            ReadbackStallDelayMs = readbackStallDelayMs;
            ReadbackStallCount = readbackStallCount;
            Format = format;
            RequestedWidth = width;
            RequestedHeight = height;
            Width = width;
            Height = height;
            _reportPath = Path.Combine(directory, role + "-fixture-report.json");
            Evidence = new JsonObject
            {
                ["role"] = role,
                ["requested_mode"] = mode,
                ["requested_format"] = format,
                ["requested_width"] = width,
                ["requested_height"] = height,
                ["set_fullscreen"] = setFullscreen,
                ["requested_swap_effect"] = requestedSwapEffect,
                ["resize_at"] = resizeAt,
                ["resize_width"] = resizeAt is null ? 0 : resizeWidth,
                ["resize_height"] = resizeAt is null ? 0 : resizeHeight,
                ["readback_stall_delay_ms"] = readbackStallDelayMs,
                ["readback_stall_count"] = readbackStallCount,
                ["pid"] = null
            };
        }

        public string Role { get; }
        public string Mode { get; }
        public bool SetFullscreen { get; }
        public string RequestedFormat { get; }
        public string RequestedSwapEffect { get; }
        public int? ResizeAt { get; }
        public int ResizeWidth { get; }
        public int ResizeHeight { get; }
        public int ReadbackStallDelayMs { get; }
        public int ReadbackStallCount { get; }
        public string Format { get; private set; }
        public int RequestedWidth { get; }
        public int RequestedHeight { get; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int RefreshNumerator { get; private set; }
        public int RefreshDenominator { get; private set; }
        public bool WindowedAtCreation { get; private set; }
        public bool AllowModeSwitch { get; private set; }
        public bool Fullscreen { get; private set; }
        public string GetFullscreenStateHresult { get; private set; } = "";
        public Process Process { get; private set; } = null!;
        public int ProcessId { get; private set; }
        public nint Hwnd { get; private set; }
        public string HwndHex { get; private set; } = "";
        public string PresentApi { get; private set; } = "";
        public string SwapEffect { get; private set; } = "";
        public bool SwapchainPreexisting { get; private set; }
        public JsonObject Ready { get; private set; } = new();
        public JsonObject Evidence { get; }
        public string? CleanupError { get; private set; }
        public JsonObject? NativeReportSummary { get; private set; }

        public async Task StartAsync()
        {
            var start = new ProcessStartInfo
            {
                FileName = _executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (ReadbackStallDelayMs > 0)
            {
                if (ReadbackStallCount <= 0)
                    throw new InvalidDataException("Readback stall count must be positive when delay is set.");
                start.EnvironmentVariables["RETRAN_HOOK_TEST_MAP_DELAY_MS"] =
                    ReadbackStallDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
                start.EnvironmentVariables["RETRAN_HOOK_TEST_MAP_DELAY_COUNT"] =
                    ReadbackStallCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            foreach (string argument in BuildArguments())
                start.ArgumentList.Add(argument);
            Process = new Process { StartInfo = start };
            if (!Process.Start()) throw new InvalidOperationException("Could not start repository fixture.");
            _started = true;
            ProcessId = Process.Id;
            Evidence["pid"] = ProcessId;
            Evidence["executable"] = _executable;
            Evidence["report_path"] = _reportPath;
            using var readyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string readyLine = await Process.StandardOutput.ReadLineAsync(readyTimeout.Token).ConfigureAwait(false)
                ?? throw new InvalidDataException(Role + " exited before FIXTURE_READY.");
            if (!readyLine.StartsWith("FIXTURE_READY ", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected fixture output: " + readyLine);
            Ready = JsonNode.Parse(readyLine.Substring("FIXTURE_READY ".Length))!.AsObject();
            ProcessId = Ready["pid"]!.GetValue<int>();
            HwndHex = Ready["hwnd"]!.GetValue<string>();
            Hwnd = checked((nint)Convert.ToInt64(HwndHex, 16));
            PresentApi = Ready["present_api"]!.GetValue<string>();
            SwapEffect = Ready["swap_effect"]!.GetValue<string>();
            Format = Ready["format"]!.GetValue<string>();
            Width = Ready["width"]!.GetValue<int>();
            Height = Ready["height"]!.GetValue<int>();
            RefreshNumerator = Ready["refresh_numerator"]!.GetValue<int>();
            RefreshDenominator = Ready["refresh_denominator"]!.GetValue<int>();
            WindowedAtCreation = Ready["windowed_at_creation"]!.GetValue<bool>();
            AllowModeSwitch = Ready["allow_mode_switch"]!.GetValue<bool>();
            Fullscreen = Ready["fullscreen"]!.GetValue<bool>();
            GetFullscreenStateHresult = Ready["get_fullscreen_state_hresult"]!.GetValue<string>();
            SwapchainPreexisting = Ready["swapchain_preexisting"]!.GetValue<bool>();
            Evidence["ready"] = Ready.DeepClone();
            Evidence["arguments"] = new JsonArray(
                BuildArguments().Select(argument => (JsonNode?)argument).ToArray());
            _stdoutTail = Process.StandardOutput.ReadToEndAsync();
            _stderr = Process.StandardError.ReadToEndAsync();
        }

        private List<string> BuildArguments()
        {
            var arguments = new List<string>
            {
                "--mode", Mode,
                "--present", "present",
                "--format", RequestedFormat,
                "--frames", "0",
                "--width", RequestedWidth.ToString(),
                "--height", RequestedHeight.ToString(),
                "--report", _reportPath
            };
            if (SetFullscreen)
            {
                arguments.Add("--set-fullscreen");
                arguments.Add("--swap-effect");
                arguments.Add(RequestedSwapEffect);
            }
            if (ResizeAt is int at)
            {
                arguments.Add("--resize-at");
                arguments.Add(at.ToString(System.Globalization.CultureInfo.InvariantCulture));
                arguments.Add("--resize-width");
                arguments.Add(ResizeWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
                arguments.Add("--resize-height");
                arguments.Add(ResizeHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return arguments;
        }

        public async Task CloseAsync()
        {
            if (_closeCompleted) return;
            if (!_started)
            {
                Evidence["has_exited"] = true;
                return;
            }
            try
            {
                _stdoutTail ??= Process.StandardOutput.ReadToEndAsync();
                _stderr ??= Process.StandardError.ReadToEndAsync();
                string cleanup = "already-exited";
                if (!Process.HasExited)
                {
                    cleanup = "CloseMainWindow";
                    Process.CloseMainWindow();
                    if (!Process.WaitForExit(5000))
                    {
                        cleanup = "Kill(entireProcessTree) after CloseMainWindow timeout";
                        Process.Kill(true);
                    }
                }
                await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Evidence["exit_code"] = Process.ExitCode;
                Evidence["cleanup"] = cleanup;
                if (_stdoutTail is not null)
                    Evidence["stdout_tail"] = await _stdoutTail.ConfigureAwait(false);
                if (_stderr is not null)
                    Evidence["stderr"] = await _stderr.ConfigureAwait(false);
                if (File.Exists(_reportPath))
                {
                    JsonObject report = JsonNode.Parse(File.ReadAllText(_reportPath))!.AsObject();
                    JsonObject? displayMode = report["requested_display_mode"]?.AsObject();
                    NativeReportSummary = new JsonObject
                    {
                        ["status"] = report["status"]?.GetValue<string>(),
                        ["mode"] = report["mode"]?.GetValue<string>(),
                        ["format"] = report["pixel_contract"]?["format"]?.GetValue<string>()
                            ?? report["format"]?.GetValue<string>(),
                        ["width"] = displayMode?["width"]?.GetValue<int>(),
                        ["height"] = displayMode?["height"]?.GetValue<int>(),
                        ["refresh_numerator"] = displayMode?["refresh_numerator"]?.GetValue<int>(),
                        ["refresh_denominator"] = displayMode?["refresh_denominator"]?.GetValue<int>(),
                        ["windowed_at_creation"] = displayMode?["windowed_at_creation"]?.GetValue<bool>(),
                        ["allow_mode_switch"] = displayMode?["allow_mode_switch"]?.GetValue<bool>(),
                        ["fullscreen"] = report["fullscreen"]?.GetValue<bool>(),
                        ["get_fullscreen_state_hresult"] = report["get_fullscreen_state_hresult"]?.GetValue<string>(),
                        ["initial_width"] = report["initial_size"]?[0]?.GetValue<int>(),
                        ["initial_height"] = report["initial_size"]?[1]?.GetValue<int>(),
                        ["final_width"] = report["final_size"]?[0]?.GetValue<int>(),
                        ["final_height"] = report["final_size"]?[1]?.GetValue<int>(),
                        ["resize_applied"] = report["resize_applied"]?.GetValue<bool>(),
                        ["frames_checked"] = report["frames_checked"]?.GetValue<ulong>(),
                        ["exact_bgra_match"] = report["self_check"]?["exact_bgra_match"]?.GetValue<bool>(),
                        ["exact_format_match"] = report["self_check"]?["exact_format_match"]?.GetValue<bool>()
                    };
                    Evidence["native_report_summary"] = NativeReportSummary.DeepClone();
                }
            }
            catch (Exception ex)
            {
                CleanupError = ex.Message;
                Evidence["cleanup_error"] = ex.ToString();
                try
                {
                    if (!Process.HasExited) Process.Kill(true);
                }
                catch (Exception killError)
                {
                    Evidence["kill_error"] = killError.ToString();
                }
            }
            finally
            {
                Evidence["has_exited"] = Process.HasExited;
                _closeCompleted = true;
            }
        }

        public bool NativeSelfCheckPassed(string expectedMode)
            => NativeFormatSelfCheckPassed(expectedMode, "BGRA8")
            && NativeReportSummary?["exact_bgra_match"]?.GetValue<bool>() == true;

        public bool NativeFormatSelfCheckPassed(string expectedMode, string expectedFormat)
            => Process.HasExited && Process.ExitCode == 0
            && NativeReportSummary?["status"]?.GetValue<string>() == "ok"
            && NativeReportSummary["mode"]?.GetValue<string>() == expectedMode
            && NativeReportSummary["format"]?.GetValue<string>() == expectedFormat
            && NativeReportSummary["width"]?.GetValue<int>() == Width
            && NativeReportSummary["height"]?.GetValue<int>() == Height
            && NativeReportSummary["refresh_numerator"]?.GetValue<int>() == RefreshNumerator
            && NativeReportSummary["refresh_denominator"]?.GetValue<int>() == RefreshDenominator
            && NativeReportSummary["windowed_at_creation"]?.GetValue<bool>() == WindowedAtCreation
            && NativeReportSummary["allow_mode_switch"]?.GetValue<bool>() == AllowModeSwitch
            && NativeReportSummary["fullscreen"]?.GetValue<bool>() == Fullscreen
            && NativeReportSummary["get_fullscreen_state_hresult"]?.GetValue<string>() == GetFullscreenStateHresult
            && NativeReportSummary["initial_width"]?.GetValue<int>() == Width
            && NativeReportSummary["initial_height"]?.GetValue<int>() == Height
            && NativeReportSummary["final_width"]?.GetValue<int>() == (ResizeAt is null ? Width : ResizeWidth)
            && NativeReportSummary["final_height"]?.GetValue<int>() == (ResizeAt is null ? Height : ResizeHeight)
            && (ResizeAt is null || NativeReportSummary["resize_applied"]?.GetValue<bool>() == true)
            && NativeReportSummary["frames_checked"]?.GetValue<ulong>() > 0
            && NativeReportSummary["exact_format_match"]?.GetValue<bool>() == true;
    }

    internal sealed class FakeOcr : ISidecarRpc
    {
        private readonly object _gate = new();
        private readonly JsonArray _frames = new();
        private ulong _previousSequence;

        public int RealFrameCount { get; private set; }
        public bool AllExactBgra { get; private set; } = true;
        public bool StrictSequences { get; private set; } = true;
        public string? Error { get; private set; }
        public JsonArray Evidence { get { lock (_gate) return _frames.DeepClone().AsArray(); } }

        public bool HasLeadingExactFrames(int width, int height, int count)
        {
            lock (_gate)
                return _frames.Count >= count
                    && HasExactFrames(_frames, 0, count, width, height);
        }

        public bool HasTrailingExactFrames(int width, int height, int count)
        {
            lock (_gate)
                return _frames.Count >= count
                    && HasExactFrames(_frames, _frames.Count - count, count, width, height);
        }

        private static bool HasExactFrames(
            JsonArray frames, int start, int count, int width, int height)
        {
            for (int index = start; index < start + count; index++)
            {
                JsonNode? frame = frames[index];
                if (frame?["width"]?.GetValue<int>() != width
                    || frame["height"]?.GetValue<int>() != height
                    || frame["exact_bgra"]?.GetValue<bool>() != true
                    || frame["strictly_increasing"]?.GetValue<bool>() != true)
                    return false;
            }
            return true;
        }

        public Task<JsonNode?> CallAsync(string method, JsonNode? parameters, CancellationToken ct)
        {
            if (method != "ocr.spot") return Task.FromResult<JsonNode?>(new JsonObject());
            if (parameters?["image"] is not null)
                return Task.FromResult<JsonNode?>(new JsonObject { ["spots"] = new JsonArray(), ["elapsed_ms"] = 0 });
            try
            {
                int width = parameters!["width"]!.GetValue<int>();
                int height = parameters["height"]!.GetValue<int>();
                long publishedSequence = parameters["seq"]!.GetValue<long>();
                int byteCount = checked(width * height * 4);
                byte[] pixels = new byte[byteCount];
                using (MemoryMappedFile mapping = MemoryMappedFile.OpenExisting(OcrShm.Name, MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, OcrShm.HeaderSize + byteCount,
                    MemoryMappedFileAccess.Read))
                {
                    if (view.ReadUInt32(0) != OcrShm.Magic || view.ReadInt32(OcrShm.OffsetVersion) != OcrShm.Version
                        || view.ReadInt32(OcrShm.OffsetWidth) != width || view.ReadInt32(OcrShm.OffsetHeight) != height
                        || view.ReadInt32(OcrShm.OffsetStride) != width * 4
                        || view.ReadInt32(OcrShm.OffsetFormat) != OcrShm.FormatBgra32
                        || view.ReadInt64(OcrShm.OffsetSeq) != publishedSequence)
                        throw new InvalidDataException("OCR shared-memory header does not match the real capture request.");
                    view.ReadArray(OcrShm.HeaderSize, pixels, 0, pixels.Length);
                }
                ulong sequence = BitConverter.ToUInt64(pixels, 0);
                bool exact = true;
                int mismatch = -1;
                byte[] expected = { unchecked((byte)(sequence * 37)), unchecked((byte)(sequence * 67)),
                    unchecked((byte)(sequence * 97)), 255 };
                for (int pixel = 2; pixel < width * height; pixel++)
                {
                    for (int channel = 0; channel < 4; channel++)
                    {
                        if (pixels[pixel * 4 + channel] == expected[channel]) continue;
                        exact = false;
                        mismatch = pixel * 4 + channel;
                        break;
                    }
                    if (!exact) break;
                }
                bool increasing;
                lock (_gate)
                {
                    RealFrameCount++;
                    increasing = RealFrameCount == 1 || sequence > _previousSequence;
                    _previousSequence = sequence;
                    AllExactBgra &= exact;
                    StrictSequences &= increasing;
                    _frames.Add(new JsonObject
                    {
                        ["ocr_seq"] = publishedSequence,
                        ["fixture_sequence"] = sequence,
                        ["width"] = width,
                        ["height"] = height,
                        ["compared_bytes"] = byteCount,
                        ["exact_bgra"] = exact,
                        ["strictly_increasing"] = increasing,
                        ["first_mismatch"] = mismatch
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["spots"] = new JsonArray(new JsonObject
                    {
                        ["box"] = new JsonArray(new JsonArray(0, 0), new JsonArray(width, 0),
                            new JsonArray(width, height), new JsonArray(0, height)),
                        ["text"] = "fixture",
                        ["score"] = 1.0
                    }),
                    ["elapsed_ms"] = 0
                });
            }
            catch (Exception ex)
            {
                Error = ex.ToString();
                throw;
            }
        }
    }

    internal sealed class FakeTranslator : ITranslator
    {
        private readonly object _gate = new();
        private readonly List<string> _inputs = new();
        public string Name => "fake-local-only";
        public int CallCount { get; private set; }
        public string[] Inputs { get { lock (_gate) return _inputs.ToArray(); } }

        public Task<string> TranslateAsync(string text, string src, string dst, CancellationToken ct = default)
        {
            Record(text, src, dst);
            return Task.FromResult("fake-vi:" + text);
        }

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string src, string dst,
            CancellationToken ct = default)
        {
            foreach (string text in texts) Record(text, src, dst);
            return Task.FromResult<IReadOnlyList<string>>(texts.Select(text => "fake-vi:" + text).ToArray());
        }

        private void Record(string text, string src, string dst)
        {
            if (src != "en" || dst != "vi") throw new InvalidDataException("Unexpected fake translation language pair.");
            lock (_gate) { CallCount++; _inputs.Add(text); }
        }
    }

    internal sealed class LoopTransport : IJsonRpcTransport
    {
        private readonly object _gate = new();
        private readonly Queue<string> _input = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly JsonArray _notifications = new();
        private bool _closed;

        public string? StateReason { get; private set; }
        public int NotificationCount { get { lock (_gate) return _notifications.Count; } }
        public JsonArray Evidence { get { lock (_gate) return _notifications.DeepClone().AsArray(); } }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_input.Count > 0) return _input.Dequeue();
                    if (_closed) return null;
                }
                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            JsonObject message = JsonNode.Parse(line)!.AsObject();
            string? method = message["method"]?.GetValue<string>();
            if (method == "translate.request_cache" && message["id"] is not null)
            {
                JsonNode? id = message["id"]!.DeepClone();
                JsonArray misses = message["params"]?["texts"]?.DeepClone().AsArray() ?? new JsonArray();
                string response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject { ["hits"] = new JsonObject(), ["misses"] = misses }
                }.ToJsonString();
                Enqueue(response);
            }
            if (method is not null && message["id"] is null)
            {
                lock (_gate)
                {
                    _notifications.Add(message.DeepClone());
                    if (method == "pipeline.state") StateReason = message["params"]?["reason"]?.GetValue<string>();
                }
            }
            return Task.CompletedTask;
        }

        public bool HasTranslation(string expected)
            => LatestTranslatedNotification()?["boxes"]?.AsArray().Any(box =>
                box?["translated"]?.GetValue<string>() == expected) == true;

        public JsonObject? LatestTranslatedNotification()
        {
            lock (_gate)
            {
                return _notifications.Reverse().FirstOrDefault(node =>
                    node?["method"]?.GetValue<string>() == "frame.translated"
                    && node["params"]?["boxes"]?.AsArray().Any(box => box?["translated"] is not null) == true)
                    ?["params"]?.DeepClone().AsObject();
            }
        }

        public bool HasCachePut(string context, string text, string translated)
        {
            lock (_gate)
            {
                return _notifications.Any(node => node?["method"]?.GetValue<string>() == "translate.put"
                    && node["params"]?["context"]?.GetValue<string>() == context
                    && node["params"]?["entries"]?.AsArray().Any(entry =>
                        entry?["text"]?.GetValue<string>() == text
                        && entry["translated"]?.GetValue<string>() == translated) == true);
            }
        }

        public void Close()
        {
            lock (_gate) _closed = true;
            _signal.Release();
        }

        private void Enqueue(string line)
        {
            lock (_gate) _input.Enqueue(line);
            _signal.Release();
        }
    }

    internal static class NativeWindow
    {
        public static nint GetForegroundWindow() => GetForegroundWindowNative();

        public static bool SetForegroundWindow(nint hwnd) => SetForegroundWindowNative(hwnd);

        public static bool AttachCurrentInput(nint targetHwnd)
        {
            uint currentThread = GetCurrentThreadId();
            uint targetThread = GetWindowThreadProcessId(targetHwnd, out _);
            return currentThread != 0 && targetThread != 0 && currentThread != targetThread
                && AttachThreadInput(currentThread, targetThread, true);
        }

        public static void DetachCurrentInput(nint targetHwnd)
        {
            uint currentThread = GetCurrentThreadId();
            uint targetThread = GetWindowThreadProcessId(targetHwnd, out _);
            if (currentThread != 0 && targetThread != 0 && currentThread != targetThread)
                AttachThreadInput(currentThread, targetThread, false);
        }

        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
        private static extern nint GetForegroundWindowNative();

        [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
        private static extern bool SetForegroundWindowNative(nint hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }

    internal sealed class DisplaySnapshot
    {
        private DEVMODE _mode;
        public int Width => checked((int)_mode.dmPelsWidth);
        public int Height => checked((int)_mode.dmPelsHeight);
        public JsonObject Evidence => new()
        {
            ["width"] = _mode.dmPelsWidth,
            ["height"] = _mode.dmPelsHeight,
            ["bits_per_pixel"] = _mode.dmBitsPerPel,
            ["frequency"] = _mode.dmDisplayFrequency
        };

        public static DisplaySnapshot Capture()
        {
            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(null, -1, ref mode)) throw new InvalidOperationException("EnumDisplaySettings failed.");
            return new DisplaySnapshot { _mode = mode };
        }

        public bool Matches(DisplaySnapshot other)
            => _mode.dmPelsWidth == other._mode.dmPelsWidth
            && _mode.dmPelsHeight == other._mode.dmPelsHeight
            && _mode.dmBitsPerPel == other._mode.dmBitsPerPel
            && _mode.dmDisplayFrequency == other._mode.dmDisplayFrequency;

        public string Restore()
        {
            int result = ChangeDisplaySettings(ref _mode, 0);
            Thread.Sleep(500);
            return "ChangeDisplaySettings=" + result;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string? deviceName, int modeNumber, ref DEVMODE mode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettings(ref DEVMODE mode, uint flags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public ushort dmSpecVersion;
            public ushort dmDriverVersion;
            public ushort dmSize;
            public ushort dmDriverExtra;
            public uint dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public uint dmDisplayOrientation;
            public uint dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel;
            public uint dmPelsWidth;
            public uint dmPelsHeight;
            public uint dmDisplayFlags;
            public uint dmDisplayFrequency;
            public uint dmICMMethod;
            public uint dmICMIntent;
            public uint dmMediaType;
            public uint dmDitherType;
            public uint dmReserved1;
            public uint dmReserved2;
            public uint dmPanningWidth;
            public uint dmPanningHeight;
        }
    }
}
'@

try {
    if ($Mode -eq 'Consent') {
        $consentProject = Join-Path $PSScriptRoot 'HookConsentSmoke.csproj'
        & dotnet run --project $consentProject --configuration Debug -p:WindowsAppSdkBootstrapInitialize=false -- --evidence-directory $runDirectory
        $smokeExitCode = $LASTEXITCODE
        if (-not [IO.File]::Exists($summaryPath)) {
            throw "Consent smoke did not write $summaryPath (dotnet exit $smokeExitCode)."
        }
        $summary = [IO.File]::ReadAllText($summaryPath) | ConvertFrom-Json
        Write-Host "Hook consent smoke ($Mode; fake injection only): $($summary.status)"
        Write-Host "Evidence: $runDirectory"
        if ($smokeExitCode -ne 0 -or $summary.status -ne 'PASS') {
            if ($summary.PSObject.Properties['harness_error'] -and $summary.harness_error) {
                Write-Error $summary.harness_error -ErrorAction Continue
            }
            exit 1
        }
        exit 0
    }

    if (-not $IsWindows) {
        throw 'This explicit live D3D11 fixture harness runs only on Windows.'
    }
    if ($Mode -eq 'CoreHost') {
        $fixture = [IO.Path]::GetFullPath($CoreHostFixture)
        $coreDirectory = [IO.Path]::GetFullPath($CoreHostCoreDirectory)
    } else {
        $fixture = [IO.Path]::GetFullPath((Join-Path $repoRoot 'ReTran.OCR\hook\target\release\d3d11_fixture.exe'))
        $coreDirectory = [IO.Path]::GetFullPath((Join-Path $repoRoot 'ReTran.Core\bin\Debug\net10.0-windows'))
    }
    $coreAssembly = Join-Path $coreDirectory 'ReTran.Core.dll'
    $nativeDll = Join-Path $coreDirectory 'native\retran_hook.dll'
    foreach ($required in @($fixture, $coreAssembly, $nativeDll)) {
        if (-not [IO.File]::Exists($required)) {
            throw "Required local build artifact is missing: $required. Build the fixture/Core first; the harness never downloads it."
        }
    }

    [System.Runtime.Loader.AssemblyLoadContext]::Default.LoadFromAssemblyPath($coreAssembly) | Out-Null

    if (-not ('ReTranHookAcceptance.Driver' -as [type])) {
        $references = @($coreAssembly) + (Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName
        Add-Type -TypeDefinition $source -Language CSharp -ReferencedAssemblies $references
    }

    if ($Mode -eq 'CoreHost') {
        $coreHostExitCode = [ReTranHookAcceptance.Driver]::RunCoreHostAsync(
            $fixture, $coreDirectory, $runDirectory, $CoreHostProcessId, $CoreHostHwnd).GetAwaiter().GetResult()
        exit $coreHostExitCode
    }

    $json = [ReTranHookAcceptance.Driver]::RunAsync(
        $fixture, $coreDirectory, $runDirectory, $Mode, $RestartCycles, $SwapEffect, $PSCommandPath).GetAwaiter().GetResult()
    [IO.File]::WriteAllText($summaryPath, $json)
    $summary = $json | ConvertFrom-Json
    Write-Host "D3D11 acceptance ($Mode): $($summary.status)"
    Write-Host "Evidence: $runDirectory"
    if ($summary.status -ne 'PASS') {
        if ($summary.PSObject.Properties['harness_error'] -and $summary.harness_error) {
            Write-Error $summary.harness_error -ErrorAction Continue
        }
        exit 1
    }
    exit 0
}
catch {
    $fallback = [ordered]@{
        schema_version = 1
        status = 'FAIL'
        mode = $Mode.ToLowerInvariant()
        exclusive_proof = $false
        exclusive_acceptance = $false
        native_hook_acceptance = $false
        fake_injection_only = ($Mode -eq 'Consent')
        evidence_scope = $(if ($Mode -eq 'Consent') { 'FAKE-INJECTION consent smoke only; not native or exclusive acceptance.' } else { 'D3D11 fixture harness failure; no acceptance claim.' })
        harness_error = $_.Exception.ToString()
        assertions = @($assertionNames | ForEach-Object {
            [ordered]@{ name = $_; mode = $Mode.ToLowerInvariant(); status = 'unrun'; details = $null }
        })
        unrun = $assertionNames
        evidence_directory = $runDirectory
    }
    [IO.File]::WriteAllText($summaryPath, ($fallback | ConvertTo-Json -Depth 8))
    Write-Error $_.Exception.ToString() -ErrorAction Continue
    Write-Host "Evidence: $runDirectory"
    exit 1
}
