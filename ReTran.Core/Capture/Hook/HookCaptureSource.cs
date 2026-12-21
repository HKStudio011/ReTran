using System.Diagnostics;

namespace ReTran.Core.Capture.Hook;

internal sealed record HookCaptureTiming
{
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    internal TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan BootstrapTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Captures owned BGRA frames, reuses a dormant hook without reinjection, and cleans up when the authorized process exits.
/// Chụp các khung BGRA sở hữu riêng, tái sử dụng hook dormant mà không inject lại và dọn tài nguyên khi process đã cấp phép thoát.
/// </summary>
public sealed class HookCaptureSource : ICaptureSource, ICaptureFailureSource, ICaptureFirstFrameTimeoutSource
{
    private readonly object _gate = new();
    private readonly HookPermitBinding _binding;
    private readonly IHookInjector _injector;
    private readonly Func<HookTarget, int, HookSharedMemory> _memoryFactory;
    private readonly HookCaptureTiming _timing;
    private readonly HookTarget _target;
    private readonly int _captureFps;
    private HookSharedMemory? _memory;
    private Thread? _reader;
    private bool _starting;
    private bool _everStarted;
    private int _running;
    private int _stopRequested;
    private int _disposed;
    private int _failureRaised;
    private int _targetExited;
    private int _bindingOwnedByMemory;

    internal HookCaptureSource(HookPermitBinding binding, IHookInjector injector)
        : this(binding, injector, static (target, fps) => new HookSharedMemory(target, fps), new HookCaptureTiming())
    {
    }

    internal HookCaptureSource(
        HookPermitBinding binding,
        IHookInjector injector,
        Func<HookTarget, int, HookSharedMemory> memoryFactory,
        HookCaptureTiming timing,
        int captureFps = 10)
    {
        _binding = binding ?? throw new ArgumentNullException(nameof(binding));
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        _memoryFactory = memoryFactory ?? throw new ArgumentNullException(nameof(memoryFactory));
        _timing = timing ?? throw new ArgumentNullException(nameof(timing));
        if (captureFps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(captureFps));
        _captureFps = captureFps;
        _target = new HookTarget(binding.Permit.ProcessId, binding.Permit.Hwnd);
    }

    /// <inheritdoc/>
    public CaptureTarget Target => _target;
    /// <inheritdoc/>
    public event EventHandler<FrameArrivedEventArgs>? FrameArrived;
    /// <inheritdoc/>
    public event EventHandler<CaptureFailedEventArgs>? Failed;
    /// <inheritdoc/>
    public bool IsRunning => Volatile.Read(ref _running) != 0 && Volatile.Read(ref _stopRequested) == 0;

    /// <inheritdoc/>
    public TimeSpan FirstFrameTimeout => _timing.BootstrapTimeout + TimeSpan.FromSeconds(2);

    /// <inheritdoc/>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_starting || _everStarted) throw new InvalidOperationException("A hook source can be started only once.");
            _starting = true;
            _everStarted = true;
        }

        try
        {
            // This is the final identity + same-bound-permit check before any mapping or injector
            // side effect. Bound permits intentionally have no in-session expiry.
            _binding.ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (_binding.IsReleased || _binding.Permit.Revoked || !_binding.Permit.Bound)
                throw new HookCaptureException("consent-denied", "the bound permit is no longer valid.");

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _memory = _memoryFactory(_target, _captureFps);
            }

            // Memory initialization can wait for the previous owner/backend. Revalidate after all
            // of that blocking work and before entering the injector at all.
            _binding.ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (_binding.IsReleased || _binding.Permit.Revoked || !_binding.Permit.Bound)
                throw new HookCaptureException("consent-denied", "the bound permit changed during memory initialization.");
            if (_memory.RequiresInjection)
            {
                try
                {
                    _injector.Inject(_binding);
                }
                catch (Exception ex)
                {
                    _memory.RequestDisable();
                    if (ex is HookCaptureException) throw;
                    throw new HookCaptureException("injection-failed", "hook injection failed.", ex);
                }
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                ObjectDisposedException.ThrowIf(!_memory.TryOwnBinding(_binding), this);
                Volatile.Write(ref _bindingOwnedByMemory, 1);
                Volatile.Write(ref _stopRequested, 0);
                _reader = new Thread(ReadLoop)
                {
                    IsBackground = true,
                    Name = $"ReTranHookCapture-{_target.ProcessId}",
                };
                Volatile.Write(ref _running, 1);
                _reader.Start();
            }
        }
        catch
        {
            Volatile.Write(ref _running, 0);
            Volatile.Write(ref _stopRequested, 1);
            HookSharedMemory? memory;
            lock (_gate)
            {
                memory = _memory;
                _memory = null;
            }
            if (memory is not null)
            {
                memory.RequestDisable();
                try
                {
                    memory.Dispose();
                }
                catch (HookCaptureException ex) when (ex.Reason == "hook-timeout")
                {
                    // The shared-memory cleanup owner remains alive. Preserve the original
                    // consent/injection failure instead of replacing it with cleanup timeout.
                }
            }
            throw;
        }
        finally
        {
            lock (_gate) _starting = false;
        }
    }

    /// <inheritdoc/>
    public void Stop()
    {
        Thread? reader;
        HookSharedMemory? memory;
        lock (_gate)
        {
            if (Volatile.Read(ref _stopRequested) != 0) return;
            Volatile.Write(ref _stopRequested, 1);
            Volatile.Write(ref _running, 0);
            reader = _reader;
            memory = _memory;
        }

        if (memory is not null)
        {
            memory.RequestStop();
            memory.Signal();
        }
        if (reader is not null && reader != Thread.CurrentThread && reader.IsAlive)
            reader.Join(_timing.StopTimeout);
        DisposeMemoryIfReaderStopped();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Stop();
            DisposeMemoryIfReaderStopped();
        }
        finally
        {
            if (Volatile.Read(ref _bindingOwnedByMemory) == 0) _binding.Dispose();
        }
    }

    private void ReadLoop()
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            while (Volatile.Read(ref _stopRequested) == 0)
            {
                if (_memory is not { } memory) break;
                if (_binding.ProcessLease?.HasExited == true)
                {
                    Volatile.Write(ref _targetExited, 1);
                    ReportFailure("hook-timeout", "authorized process exited.");
                    break;
                }
                memory.PulseCoreHeartbeat();
                HookControlSnapshot snapshot = memory.ReadControl();
                if (snapshot.TerminalStatus != 0)
                {
                    ReportFailure(TerminalReason(snapshot.TerminalStatus),
                        $"native hook terminal status {snapshot.TerminalStatus}; HRESULT 0x{snapshot.LastErrorHResult:X8}.");
                    break;
                }
                if (snapshot.BackendState == 5)
                {
                    ReportFailure("protocol-error", "native hook entered Error without a terminal status.");
                    break;
                }

                if (snapshot.HookHeartbeatQpc != 0)
                {
                    if (Stopwatch.GetElapsedTime(snapshot.HookHeartbeatQpc) > _timing.HeartbeatTimeout)
                    {
                        ReportFailure("hook-timeout", "native hook heartbeat became stale.");
                        break;
                    }
                }
                else if (Stopwatch.GetElapsedTime(started) > _timing.BootstrapTimeout)
                {
                    ReportFailure("hook-timeout", "native hook did not publish a heartbeat during bootstrap.");
                    break;
                }

                Frame? frame = memory.ReadLatest();
                if (frame is not null) Emit(frame);
                memory.Wait(_timing.PollInterval);
            }
        }
        catch (Exception ex) when (Volatile.Read(ref _stopRequested) == 0)
        {
            string reason = ex is HookCaptureException hook ? hook.Reason : "protocol-error";
            ReportFailure(reason, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            DisposeMemoryIfReaderStopped();
        }
    }

    private void Emit(Frame frame)
    {
        EventHandler<FrameArrivedEventArgs>? handler = FrameArrived;
        if (handler is null)
        {
            frame.Dispose();
            return;
        }
        handler(this, new FrameArrivedEventArgs(frame));
    }

    private void ReportFailure(string reason, string message)
    {
        if (Interlocked.Exchange(ref _failureRaised, 1) != 0) return;
        Volatile.Write(ref _running, 0);
        Volatile.Write(ref _stopRequested, 1);
        _memory?.RequestDisable();
        _memory?.Signal();
        Failed?.Invoke(this, new CaptureFailedEventArgs(reason, message));
    }

    private void DisposeMemoryIfReaderStopped()
    {
        HookSharedMemory? memory = null;
        lock (_gate)
        {
            if (_reader is { IsAlive: true } && Thread.CurrentThread != _reader) return;
            if (Volatile.Read(ref _stopRequested) == 0 && Volatile.Read(ref _disposed) == 0) return;
            memory = _memory;
            _memory = null;
        }
        try
        {
            if (Volatile.Read(ref _targetExited) != 0 || _binding.ProcessLease?.HasExited == true)
                memory?.DisposeAfterProcessExit();
            else
                memory?.Dispose();
        }
        catch (HookCaptureException ex) when (ex.Reason == "hook-timeout")
        {
            // Dispose can run on the reader itself. Convert only the typed timeout to the existing
            // once-only failure event; the shared-memory cleanup owner remains responsible for handles.
            ReportFailure("hook-timeout", ex.Message);
        }
    }

    private static string TerminalReason(uint status) => status switch
    {
        1 => "unsupported-format",
        2 => "device-lost",
        3 => "protocol-error",
        4 => "backend-panic",
        5 => "hook-timeout",
        6 => "injection-failed",
        7 => "consent-denied",
        _ => "protocol-error",
    };
}
