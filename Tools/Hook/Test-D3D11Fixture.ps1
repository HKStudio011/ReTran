[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Windowed', 'Exclusive', 'Consent')]
    [string]$Mode,

    [ValidateRange(10, [int]::MaxValue)]
    [int]$RestartCycles = 10,

    [ValidateSet('flip-discard', 'discard', 'sequential')]
    [string]$SwapEffect = 'flip-discard'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Mode -eq 'Exclusive' -and $RestartCycles -lt 10) {
    throw 'RestartCycles must be at least 10 for Exclusive mode.'
}
if ($Mode -eq 'Windowed' -and $SwapEffect -ne 'flip-discard') {
    throw 'SwapEffect must be flip-discard for Windowed mode; windowed fixtures never receive exclusive transition arguments.'
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$evidenceRoot = Join-Path $env:LOCALAPPDATA 'Temp\opencode\retran-hook'
$runDirectory = Join-Path $evidenceRoot ("acceptance-{0}-{1:yyyyMMdd-HHmmss}-{2}" -f $Mode.ToLowerInvariant(), [DateTimeOffset]::UtcNow, [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $runDirectory | Out-Null
$summaryPath = Join-Path $runDirectory 'summary.json'
$assertionNames = if ($Mode -eq 'Consent') {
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
    @(
        'fixture.preexisting_swapchain',
        'identity.consented_hwnd',
        'consent.other_hwnd_denied',
        'capture.exact_bgra_strict_sequences',
        'capture.selected_hwnd_isolation',
        'translation.frame_translated',
        'capture.unsupported_format_typed_reason',
        'fixture.native_self_check',
        'cleanup.processes_display'
    )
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
            int requestedRestartCycles, string requestedSwapEffect)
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
                    requestedRestartCycles, requestedSwapEffect)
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
        private static readonly string[] AssertionNames =
        {
            "fixture.preexisting_swapchain",
            "identity.consented_hwnd",
            "consent.other_hwnd_denied",
            "capture.exact_bgra_strict_sequences",
            "capture.selected_hwnd_isolation",
            "translation.frame_translated",
            "capture.unsupported_format_typed_reason",
            "fixture.native_self_check",
            "cleanup.processes_display"
        };

        private readonly string _fixturePath;
        private readonly string _coreDirectory;
        private readonly string _directory;
        private readonly string _mode;
        private readonly int _requestedRestartCycles;
        private readonly string _requestedSwapEffect;
        private readonly string _fixtureHash;
        private readonly JsonArray _assertions = new();
        private readonly JsonArray _processes = new();
        private readonly JsonObject _summary = new();
        private readonly DisplaySnapshot _displayBefore;
        private readonly StringWriter _coreErrors = new();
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
            int requestedRestartCycles, string requestedSwapEffect)
        {
            _fixturePath = Path.GetFullPath(fixturePath);
            _coreDirectory = Path.GetFullPath(coreDirectory);
            _directory = Path.GetFullPath(evidenceDirectory);
            _mode = mode.ToLowerInvariant();
            _requestedRestartCycles = requestedRestartCycles;
            _requestedSwapEffect = requestedSwapEffect;
            _fixtureHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_fixturePath))).ToLowerInvariant();
            _displayBefore = DisplaySnapshot.Capture();
            foreach (string name in AssertionNames)
            {
                _assertions.Add(new JsonObject
                {
                    ["name"] = name,
                    ["mode"] = _mode,
                    ["status"] = "unrun",
                    ["details"] = null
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

                _manager = CreateManager(_coreDirectory);
                JsonNode inspection = (await _manager.InspectAsync(new JsonObject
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
                    await _manager.AuthorizeAsync(new JsonObject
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

                _ocr = new FakeOcr();
                _translator = new FakeTranslator();
                var registry = new TranslatorRegistry();
                registry.Register(_translator);
                _transport = new LoopTransport();
                var server = new JsonRpcServer();
                _serverCts = new CancellationTokenSource();
                _serverTask = server.RunAsync(_transport, _serverCts.Token);
                _host = new PipelineHost(_ocr, registry, server, _coreErrors,
                    sourceFactory: null, annotator: null, annotatorFps: 10,
                    preparedHookFactory: _manager.PrepareSourceAsync);

                JsonNode authorized = (await _manager.AuthorizeAsync(new JsonObject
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
                await _host.StartAsync(start, CancellationToken.None).ConfigureAwait(false);
                await WaitUntilAsync(() => _ocr.RealFrameCount >= 3
                    && _transport.HasTranslation("fake-vi:fixture"), TimeSpan.FromSeconds(25),
                    () => _ocr.Error ?? _transport.StateReason ?? _coreErrors.ToString()).ConfigureAwait(false);

                JsonArray capturedFrames = _ocr.Evidence;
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

                JsonObject? translated = _transport.LatestTranslatedNotification();
                bool cachePut = _transport.HasCachePut("d3d11_fixture.exe", "fixture", "fake-vi:fixture");
                Require("translation.frame_translated",
                    translated?["w"]?.GetValue<int>() == _selected.Width
                    && translated["h"]?.GetValue<int>() == _selected.Height
                    && _translator.CallCount > 0 && cachePut && _transport.HasTranslation("fake-vi:fixture"),
                    new { notification = translated, fakeTranslatorCalls = _translator.CallCount,
                        fakeTranslatorInputs = _translator.Inputs, cachePut, externalProvider = false });

                // End the primary session before a separate windowed non-BGRA fixture proves the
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
            bool setFullscreen = false)
        {
            var fixture = new Fixture(
                _fixturePath, role, mode, format, width, height, _directory,
                setFullscreen, _requestedSwapEffect);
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

            bool nativeOk = _selected?.NativeSelfCheckPassed(_mode) == true
                && _decoy?.NativeSelfCheckPassed(_mode == "exclusive" ? "windowed" : _mode) == true;
            Record("fixture.native_self_check", nativeOk,
                new { selected = _selected?.NativeReportSummary, decoy = _decoy?.NativeReportSummary });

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
                    coreProcessStarted = false, errors = _cleanupErrors });
        }

        private void FinalizeEvidence()
        {
            bool pass = !_summary.ContainsKey("harness_error")
                && _assertions.All(node => node?["status"]?.GetValue<string>() == "pass");
            _summary["schema_version"] = 1;
            _summary["status"] = pass ? "PASS" : "FAIL";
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
            _summary["core_process_started"] = false;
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

        private static HookSessionManager CreateManager(string coreDirectory)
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

        private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> diagnostics)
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
            bool setFullscreen, string requestedSwapEffect)
        {
            _executable = executable;
            Role = role;
            Mode = mode;
            SetFullscreen = setFullscreen;
            RequestedFormat = format;
            RequestedSwapEffect = requestedSwapEffect;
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
                ["pid"] = null
            };
        }

        public string Role { get; }
        public string Mode { get; }
        public bool SetFullscreen { get; }
        public string RequestedFormat { get; }
        public string RequestedSwapEffect { get; }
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
            && NativeReportSummary["final_width"]?.GetValue<int>() == Width
            && NativeReportSummary["final_height"]?.GetValue<int>() == Height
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
            if ($summary.harness_error) { Write-Error $summary.harness_error -ErrorAction Continue }
            exit 1
        }
        exit 0
    }

    if (-not $IsWindows) {
        throw 'This explicit live D3D11 fixture harness runs only on Windows.'
    }
    $fixture = [IO.Path]::GetFullPath((Join-Path $repoRoot 'ReTran.OCR\hook\target\release\d3d11_fixture.exe'))
    $coreDirectory = [IO.Path]::GetFullPath((Join-Path $repoRoot 'ReTran.Core\bin\Debug\net10.0-windows'))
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

    $json = [ReTranHookAcceptance.Driver]::RunAsync(
        $fixture, $coreDirectory, $runDirectory, $Mode, $RestartCycles, $SwapEffect).GetAwaiter().GetResult()
    [IO.File]::WriteAllText($summaryPath, $json)
    $summary = $json | ConvertFrom-Json
    Write-Host "D3D11 acceptance ($Mode): $($summary.status)"
    Write-Host "Evidence: $runDirectory"
    if ($summary.status -ne 'PASS') {
        if ($summary.harness_error) { Write-Error $summary.harness_error -ErrorAction Continue }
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
