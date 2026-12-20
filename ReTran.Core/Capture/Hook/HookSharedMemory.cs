using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ReTran.Core.Capture.Hook;

internal readonly record struct HookControlSnapshot(
    uint RequestedState,
    ulong Generation,
    byte[] Nonce,
    uint CaptureFps,
    uint BackendApi,
    uint BackendState,
    uint TerminalStatus,
    uint RequiredWidth,
    uint RequiredHeight,
    ulong FrameMapGeneration,
    uint FrameMapReady,
    long CoreHeartbeatQpc,
    long HookHeartbeatQpc,
    int LastErrorHResult,
    ulong RequiredMappingBytes,
    ulong LatestPublishedSequence);

internal sealed class HookSharedMemory : IDisposable
{
    private const int ControlBytes = 256;
    private const uint WaitObject0 = 0;
    private const uint WaitAbandoned = 0x80;
    private const uint WaitTimeout = 0x102;
    private const uint SessionWaitMs = 2_000;
    private static readonly TimeSpan DormantTimeout = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly int _pid;
    private readonly nint _hwnd;
    private readonly int _captureFps;
    private readonly Action<HookControlSnapshot>? _beforeFrameMapPublish;
    private readonly NativeHandle _sessionMutex;
    private MutexOwner? _mutexOwner;
    private MemoryMappedFile? _controlMapping;
    private MemoryMappedViewAccessor? _control;
    private NativeHandle? _controlEvent;
    private FrameMapResources? _frame;
    private byte[] _nonce = [];
    private bool _initialized;
    private bool _quiescenceRequired;
    private Task? _cleanupOwner;
    private bool _disposed;
    private bool _targetExited;
    private IHookProcessLease? _processLease;
    private HookPermitBinding? _binding;

    internal HookSharedMemory(
        HookTarget target,
        int captureFps = 10,
        Action? beforeMutexWait = null,
        Action<HookControlSnapshot>? beforeFrameMapPublish = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.ProcessId <= 0 || target.Hwnd == 0)
            throw new ArgumentException("Hook target PID/HWND is invalid.", nameof(target));
        if (captureFps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(captureFps));
        _pid = target.ProcessId;
        _hwnd = target.Hwnd;
        _captureFps = captureFps;
        _beforeFrameMapPublish = beforeFrameMapPublish;
        _sessionMutex = NativeMethods.CreateMutex($@"Local\ReTran.Hook.SessionMutex.V1.{_pid}");
        try
        {
            _mutexOwner = new MutexOwner(_sessionMutex, beforeMutexWait);
            uint wait = _mutexOwner.WaitResult;
            if (wait is not (WaitObject0 or WaitAbandoned))
                throw Denied($"another active hook session owns this process (wait=0x{wait:X8}, error={Marshal.GetLastWin32Error()}).");
            _controlMapping = NativeMethods.CreateMapping($@"Local\ReTran.Hook.Control.V1.{_pid}", ControlBytes);
            _control = _controlMapping.CreateViewAccessor(0, ControlBytes, MemoryMappedFileAccess.ReadWrite);
            _controlEvent = NativeMethods.CreateEvent($@"Local\ReTran.Hook.ControlEvent.V1.{_pid}");
            InitializeControl();
            _initialized = true;
        }
        catch
        {
            if (_quiescenceRequired) StartCleanupOwner();
            else ReleaseResources();
            throw;
        }
    }

    internal ulong Generation { get; private set; }
    internal bool RequiresInjection { get; private set; } = true;

    internal bool TryOwnBinding(HookPermitBinding binding)
    {
        lock (_gate)
        {
            if (_disposed || _cleanupOwner is not null) return false;
            _binding = binding;
            _processLease = binding.ProcessLease;
            return true;
        }
    }

    internal HookControlSnapshot ReadControl()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return ParseControl(ReadControlBytes(), _pid);
        }
    }

    internal Frame? ReadLatest()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            HookControlSnapshot snapshot = ParseControl(ReadControlBytes(), _pid);
            if (snapshot.Generation != Generation || !snapshot.Nonce.AsSpan().SequenceEqual(_nonce))
                throw Protocol("control session changed.");

            if (snapshot.BackendState is 1 or 3 && snapshot.FrameMapReady == 0)
            {
                if (!CreateFrameMap(snapshot)) return null;
            }
            else if (snapshot.FrameMapReady == 1
                && (_frame is null || _frame.Generation != snapshot.FrameMapGeneration))
                throw Protocol("ready frame-map generation is stale or foreign.");

            if (_frame is null || snapshot.FrameMapReady != 1
                || snapshot.FrameMapGeneration != _frame.Generation)
                return null;
            return _frame.Ring.ReadLatest();
        }
    }

    internal void PulseCoreHeartbeat()
    {
        lock (_gate)
        {
            if (_disposed || _control is null) return;
            _control.Write(88, Stopwatch.GetTimestamp());
            Thread.MemoryBarrier();
        }
    }

    internal void RequestStop() => SetRequestedState(2);

    internal void RequestDisable() => SetRequestedState(0);

    internal void Signal()
    {
        lock (_gate)
        {
            if (_controlEvent is not null) NativeMethods.SetEvent(_controlEvent);
            if (_frame is not null) NativeMethods.SetEvent(_frame.Event);
        }
    }

    internal void Wait(TimeSpan timeout)
    {
        nint[] handles;
        lock (_gate)
        {
            if (_disposed || _controlEvent is null) return;
            handles = _frame is null
                ? [_controlEvent.DangerousGetHandle()]
                : [_controlEvent.DangerousGetHandle(), _frame.Event.DangerousGetHandle()];
        }
        uint milliseconds = checked((uint)Math.Clamp((int)timeout.TotalMilliseconds, 0, int.MaxValue));
        _ = NativeMethods.WaitForMultipleObjects(checked((uint)handles.Length), handles, false, milliseconds);
    }

    internal static void Disable(int processId)
    {
        try
        {
            using MemoryMappedFile mapping = MemoryMappedFile.OpenExisting(
                $@"Local\ReTran.Hook.Control.V1.{processId}", MemoryMappedFileRights.ReadWrite);
            using MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, ControlBytes, MemoryMappedFileAccess.ReadWrite);
            using EventWaitHandle controlEvent = EventWaitHandle.OpenExisting($@"Local\ReTran.Hook.ControlEvent.V1.{processId}");
            view.Write(20, 0u);
            Thread.MemoryBarrier();
            controlEvent.Set();
        }
        catch (FileNotFoundException)
        {
            // No bootstrap object means a late worker has nothing valid to attach to.
        }
        catch (IOException)
        {
            // Treat a vanished bootstrap object the same as a missing one.
        }
    }

    internal void DisposeAfterProcessExit()
    {
        lock (_gate) _targetExited = true;
        Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed || _cleanupOwner is not null) return;
            if (_initialized)
            {
                _quiescenceRequired = true;
                if (_control!.ReadUInt32(20) != 0) _control.Write(20, 2u);
                Thread.MemoryBarrier();
                Signal();
                if (!WaitForNativeQuiescence(DormantTimeout))
                {
                    // A background owner keeps the control objects and mutex until the native
                    // backend acknowledges. The caller gets a bounded, typed failure instead.
                    StartCleanupOwner();
                    throw new HookCaptureException("hook-timeout", "native backend did not become quiescent in time.");
                }
            }
            _disposed = true;
            ReleaseResources();
        }
    }

    private void InitializeControl()
    {
        byte[] existingBytes = ReadControlBytes();
        HookControlSnapshot? previous = null;
        if (existingBytes.Any(b => b != 0))
        {
            previous = ParseControl(existingBytes, _pid);
            // A zero heartbeat can mean a worker is still initializing. Never replace a live
            // generation until that worker acknowledges Disabled with Dormant/Error/terminal.
            if (previous.Value.BackendState is not (4 or 5)) DisablePreviousBackend();
            RequiresInjection = false;
        }

        ulong generation = previous is null ? 1 : checked(previous.Value.Generation + 1);
        byte[] nonce;
        do nonce = RandomNumberGenerator.GetBytes(16);
        while (nonce.All(b => b == 0));

        _control!.WriteArray(0, new byte[ControlBytes], 0, ControlBytes);
        _control.WriteArray(0, "RTHKCTL1"u8.ToArray(), 0, 8);
        _control.Write(8, 1u);
        _control.Write(12, (uint)ControlBytes);
        _control.Write(16, (uint)_pid);
        _control.Write(20, 0u);
        _control.Write(24, _hwnd.ToInt64());
        _control.Write(32, generation);
        _control.WriteArray(40, nonce, 0, nonce.Length);
        _control.Write(56, (uint)_captureFps);
        _control.Write(60, 0u);
        _control.Write(64, 0u);
        _control.Write(68, 0u);
        _control.Write(72, 0u);
        _control.Write(76, 0u);
        _control.Write(80, 0UL);
        _control.Write(88, Stopwatch.GetTimestamp());
        _control.Write(96, 0L);
        _control.Write(104, 0);
        _control.Write(108, 0u);
        _control.Write(160, 0UL);
        Thread.MemoryBarrier();

        HookControlSnapshot published = ParseControl(ReadControlBytes(), _pid);
        if (published.Generation != generation || !published.Nonce.AsSpan().SequenceEqual(nonce))
            throw Protocol("bootstrap validation failed.");
        Generation = generation;
        _nonce = nonce;
        _control.Write(20, 1u);
        Thread.MemoryBarrier();
        NativeMethods.SetEvent(_controlEvent!);
    }

    private void DisablePreviousBackend()
    {
        _quiescenceRequired = true;
        _control!.Write(20, 0u);
        Thread.MemoryBarrier();
        NativeMethods.SetEvent(_controlEvent!);
        if (!WaitForNativeQuiescence(DormantTimeout))
            throw new HookCaptureException("hook-timeout", "the previous native backend did not become dormant in time.");
    }

    private bool WaitForNativeQuiescence(TimeSpan timeout)
    {
        long deadline = Stopwatch.GetTimestamp() + checked((long)(Stopwatch.Frequency * timeout.TotalSeconds));
        do
        {
            if (IsNativeQuiescent()) return true;
            Thread.Sleep(10);
        } while (Stopwatch.GetTimestamp() < deadline);
        return IsNativeQuiescent();
    }

    private bool IsNativeQuiescent()
    {
        if (_targetExited || (_binding?.IsReleased == false && _processLease?.HasExited == true)) return true;
        try
        {
            HookControlSnapshot current = ParseControl(ReadControlBytes(), _pid);
            return current.BackendState is 4 or 5 || current.TerminalStatus != 0;
        }
        catch (Exception ex) when (ex is HookCaptureException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void StartCleanupOwner()
    {
        if (_cleanupOwner is not null) return;
        // The task holds this object and every native resource until quiescence. If the backend
        // never acknowledges, the session mutex remains owned and a replacement cannot start.
        _cleanupOwner = Task.Run(() =>
        {
            while (true)
            {
                lock (_gate)
                {
                    if (IsNativeQuiescent())
                    {
                        _disposed = true;
                        ReleaseResources();
                        return;
                    }
                    try { Signal(); } catch (Exception) { /* keep the cleanup owner alive */ }
                }
                Thread.Sleep(10);
            }
        });
    }

    private bool CreateFrameMap(HookControlSnapshot snapshot)
    {
        HookFrameMapLayout layout;
        try
        {
            layout = HookProtocol.CreateLayout(snapshot.RequiredWidth, snapshot.RequiredHeight);
        }
        catch (InvalidDataException ex)
        {
            throw Protocol($"invalid required frame geometry: {ex.Message}");
        }
        if (layout.MappingBytes != snapshot.RequiredMappingBytes)
            throw Protocol($"required mapping bytes do not match dimensions (required={snapshot.RequiredMappingBytes}, computed={layout.MappingBytes}, {snapshot.RequiredWidth}x{snapshot.RequiredHeight}).");
        int mappingBytes = checked((int)layout.MappingBytes);
        ulong generation = checked(snapshot.FrameMapGeneration + 1);
        if (generation == 0) throw Protocol("frame-map generation exhausted.");
        string suffix = $"{_pid}.{Generation}.{generation}";
        MemoryMappedFile? mapping = null;
        MemoryMappedViewAccessor? view = null;
        NativeHandle? frameEvent = null;
        FrameMapResources? owned = null;
        try
        {
            mapping = NativeMethods.CreateMapping($@"Local\ReTran.Hook.Frames.V1.{suffix}", mappingBytes);
            view = mapping.CreateViewAccessor(0, mappingBytes, MemoryMappedFileAccess.ReadWrite);
            frameEvent = NativeMethods.CreateEvent($@"Local\ReTran.Hook.FrameEvent.V1.{suffix}");
            view.WriteArray(0, "RTHKFRM1"u8.ToArray(), 0, 8);
            view.Write(8, 1u);
            view.Write(12, 128u);
            view.Write(16, generation);
            view.WriteArray(24, _nonce, 0, _nonce.Length);
            view.Write(40, layout.Width);
            view.Write(44, layout.Height);
            view.Write(48, layout.Stride);
            view.Write(52, 1u);
            view.Write(56, 3u);
            view.Write(60, 64u);
            view.Write(64, layout.SlotStrideBytes);
            view.Write(72, layout.MappingBytes);
            view.WriteArray(80, new byte[48], 0, 48);
            for (int slot = 0; slot < 3; slot++)
            {
                int offset = checked(128 + slot * (int)layout.SlotStrideBytes);
                view.WriteArray(offset, new byte[64], 0, 64);
            }
            Thread.MemoryBarrier();
            var ring = new HookFrameRing(view, layout.MappingBytes, generation, _nonce);
            var replacement = new FrameMapResources(mapping, view, frameEvent, ring, generation);
            owned = replacement;
            mapping = null;
            view = null;
            frameEvent = null;
            // This seam runs under `_gate` immediately before publication; keep it short and non-reentrant.
            _beforeFrameMapPublish?.Invoke(snapshot);
            HookControlSnapshot current = ReadStableControl();
            if (!SameFrameMapHandshake(snapshot, current)) return false;
            FrameMapResources? previous = _frame;
            _frame = replacement;
            owned = null;
            _control!.Write(80, generation);
            Thread.MemoryBarrier();
            _control.Write(108, 1u);
            Thread.MemoryBarrier();
            NativeMethods.SetEvent(_controlEvent!);
            previous?.Dispose();
            return true;
        }
        finally
        {
            owned?.Dispose();
            frameEvent?.Dispose();
            view?.Dispose();
            mapping?.Dispose();
        }
    }

    private void SetRequestedState(uint state)
    {
        lock (_gate)
        {
            if (_control is null) return;
            _control.Write(20, state);
            Thread.MemoryBarrier();
            if (_controlEvent is not null) NativeMethods.SetEvent(_controlEvent);
            if (_frame is not null) NativeMethods.SetEvent(_frame.Event);
        }
    }

    private HookControlSnapshot ReadStableControl(int attempts = 5)
    {
        HookControlSnapshot? previous = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            HookControlSnapshot current = ParseControl(ReadControlBytes(), _pid);
            if (previous is { } last && SameFrameMapHandshake(last, current)) return current;
            previous = current;
        }
        throw Protocol("control handshake did not stabilize.");
    }

    private static bool SameFrameMapHandshake(HookControlSnapshot left, HookControlSnapshot right) =>
        left.RequestedState == right.RequestedState
        && left.Generation == right.Generation
        && left.Nonce.AsSpan().SequenceEqual(right.Nonce)
        && left.CaptureFps == right.CaptureFps
        && left.BackendApi == right.BackendApi
        && left.BackendState == right.BackendState
        && left.TerminalStatus == right.TerminalStatus
        && left.RequiredWidth == right.RequiredWidth
        && left.RequiredHeight == right.RequiredHeight
        && left.FrameMapGeneration == right.FrameMapGeneration
        && left.FrameMapReady == right.FrameMapReady
        && left.RequiredMappingBytes == right.RequiredMappingBytes;

    private byte[] ReadControlBytes()
    {
        byte[] bytes = new byte[ControlBytes];
        int read = _control!.ReadArray(0, bytes, 0, bytes.Length);
        if (read != bytes.Length) throw Protocol("short control mapping.");
        Thread.MemoryBarrier();
        return bytes;
    }

    private static HookControlSnapshot ParseControl(byte[] bytes, int pid)
    {
        if (!bytes.AsSpan(0, 8).SequenceEqual("RTHKCTL1"u8)) throw Protocol("control magic.");
        if (U32(bytes, 8) != 1 || U32(bytes, 12) != ControlBytes) throw Protocol("control version/size.");
        if (U32(bytes, 16) != (uint)pid) throw Protocol("control PID.");
        uint requested = U32(bytes, 20);
        uint backend = U32(bytes, 64);
        uint terminal = U32(bytes, 68);
        uint ready = U32(bytes, 108);
        if (requested > 2 || backend > 5 || terminal > 7 || ready > 1) throw Protocol("control enum.");
        ulong generation = U64(bytes, 32);
        uint fps = U32(bytes, 56);
        byte[] nonce = bytes.AsSpan(40, 16).ToArray();
        if (generation == 0 || fps is < 1 or > 60 || nonce.All(b => b == 0)) throw Protocol("control session.");
        if (bytes.AsSpan(184, 72).IndexOfAnyExcept((byte)0) >= 0) throw Protocol("control reserved bytes.");
        return new(requested, generation, nonce, fps, U32(bytes, 60), backend, terminal,
            U32(bytes, 72), U32(bytes, 76), U64(bytes, 80), ready,
            I64(bytes, 88), I64(bytes, 96), I32(bytes, 104), U64(bytes, 160), U64(bytes, 112));
    }

    private static uint U32(byte[] bytes, int offset) => BitConverter.ToUInt32(bytes, offset);
    private static int I32(byte[] bytes, int offset) => BitConverter.ToInt32(bytes, offset);
    private static ulong U64(byte[] bytes, int offset) => BitConverter.ToUInt64(bytes, offset);
    private static long I64(byte[] bytes, int offset) => BitConverter.ToInt64(bytes, offset);

    private void ReleaseResources()
    {
        _frame?.Dispose();
        _frame = null;
        _control?.Dispose();
        _control = null;
        _controlMapping?.Dispose();
        _controlMapping = null;
        _controlEvent?.Dispose();
        _controlEvent = null;
        _mutexOwner?.Dispose();
        _mutexOwner = null;
        _processLease = null;
        _binding?.Dispose();
        _binding = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static HookCaptureException Denied(string message) => new("consent-denied", message);
    private static HookCaptureException Protocol(string message) => new("protocol-error", message);

    private sealed class MutexOwner
    {
        private readonly NativeHandle _mutex;
        private readonly ManualResetEventSlim _release = new(false);
        private readonly TaskCompletionSource<uint> _acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;
        private readonly Action? _beforeWait;
        private int _disposeSignaled;
        private int _eventDisposed;

        internal MutexOwner(NativeHandle mutex, Action? beforeWait)
        {
            _mutex = mutex;
            _beforeWait = beforeWait;
            _thread = new Thread(Run) { IsBackground = true, Name = "ReTranHookSessionMutex" };
            _thread.Start();
            WaitResult = _acquired.Task.GetAwaiter().GetResult();
        }

        internal uint WaitResult { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeSignaled, 1) == 0) _release.Set();
            bool completed = _completed.Task.IsCompleted || !_thread.IsAlive;
            if (!completed && Thread.CurrentThread != _thread)
                completed = _thread.Join(TimeSpan.FromSeconds(2));
            if (!completed)
            {
                // The continuation owns the event until the worker has passed Wait/ReleaseMutex.
                // Do not dispose it on this bounded caller's timeout path.
                DisposeEventWhenCompleted();
                throw new HookCaptureException("hook-timeout", "session mutex owner did not stop in time.");
            }
            DisposeEvent();
        }

        private void DisposeEventWhenCompleted()
        {
            _ = _completed.Task.ContinueWith(_ => DisposeEvent(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void DisposeEvent()
        {
            if (Interlocked.Exchange(ref _eventDisposed, 1) == 0) _release.Dispose();
        }

        private void Run()
        {
            bool owned = false;
            try
            {
                uint wait = NativeMethods.WaitForSingleObject(_mutex, SessionWaitMs);
                owned = wait is WaitObject0 or WaitAbandoned;
                _acquired.TrySetResult(wait);
                if (!owned) return;
                _beforeWait?.Invoke();
                _release.Wait();
                NativeMethods.ReleaseMutex(_mutex);
            }
            finally
            {
                _acquired.TrySetResult(0xFFFF_FFFF);
                _mutex.Dispose();
                _completed.TrySetResult();
            }
        }
    }

    private sealed class FrameMapResources(
        MemoryMappedFile mapping,
        MemoryMappedViewAccessor view,
        NativeHandle frameEvent,
        HookFrameRing ring,
        ulong generation) : IDisposable
    {
        public MemoryMappedFile Mapping { get; } = mapping;
        public MemoryMappedViewAccessor View { get; } = view;
        public NativeHandle Event { get; } = frameEvent;
        public HookFrameRing Ring { get; } = ring;
        public ulong Generation { get; } = generation;

        public void Dispose()
        {
            Event.Dispose();
            View.Dispose();
            Mapping.Dispose();
        }
    }

    private sealed class NativeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal NativeHandle(nint rawHandle) : base(ownsHandle: true) => handle = rawHandle;
        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal nint SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
    }

    private static class NativeMethods
    {
        private const uint PageReadWrite = 0x04;
        private static readonly nint InvalidFileHandle = new(-1);

        internal static MemoryMappedFile CreateMapping(string name, long bytes)
        {
            nint descriptor = CurrentUserSecurityDescriptor();
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptor,
                };
                nint handle = CreateFileMappingW(InvalidFileHandle, ref attributes, PageReadWrite,
                    (uint)((ulong)bytes >> 32), (uint)(ulong)bytes, name);
                if (handle == 0) throw Win32();
                using var owned = new NativeHandle(handle);
                return MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
            }
            finally
            {
                _ = LocalFree(descriptor);
            }
        }

        internal static NativeHandle CreateEvent(string name)
        {
            nint descriptor = CurrentUserSecurityDescriptor();
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptor,
                };
                nint handle = CreateEventW(ref attributes, false, false, name);
                if (handle == 0) throw Win32();
                return new NativeHandle(handle);
            }
            finally
            {
                _ = LocalFree(descriptor);
            }
        }

        internal static NativeHandle CreateMutex(string name)
        {
            nint descriptor = CurrentUserSecurityDescriptor();
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptor,
                };
                nint handle = CreateMutexW(ref attributes, false, name);
                if (handle == 0) throw Win32();
                return new NativeHandle(handle);
            }
            finally
            {
                _ = LocalFree(descriptor);
            }
        }

        internal static uint WaitForSingleObject(NativeHandle handle, uint milliseconds) =>
            WaitForSingleObjectNative(handle, milliseconds);

        internal static uint WaitForMultipleObjects(uint count, nint[] handles, bool waitAll, uint milliseconds) =>
            WaitForMultipleObjectsNative(count, handles, waitAll, milliseconds);

        internal static void SetEvent(NativeHandle handle)
        {
            if (!SetEventNative(handle)) throw Win32();
        }

        internal static void ReleaseMutex(NativeHandle handle)
        {
            if (!ReleaseMutexNative(handle)) throw Win32();
        }

        internal static bool CloseHandle(nint handle) => CloseHandleNative(handle);

        private static nint CurrentUserSecurityDescriptor()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            string sid = identity.User?.Value ?? throw new InvalidOperationException("Current Windows user has no SID.");
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    $"D:P(A;;GA;;;{sid})", 1, out nint descriptor, out _))
                throw Win32();
            return descriptor;
        }

        private static Win32Exception Win32() => new(Marshal.GetLastWin32Error());

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string securityDescriptor, uint revision, out nint converted, out nuint size);

        [DllImport("kernel32.dll")]
        private static extern nint LocalFree(nint memory);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateFileMappingW(
            nint file, ref SecurityAttributes attributes, uint protect,
            uint maximumSizeHigh, uint maximumSizeLow, string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateEventW(
            ref SecurityAttributes attributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
            [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateMutexW(
            ref SecurityAttributes attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

        [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
        private static extern uint WaitForSingleObjectNative(NativeHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", EntryPoint = "WaitForMultipleObjects", SetLastError = true)]
        private static extern uint WaitForMultipleObjectsNative(
            uint count, [In] nint[] handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);

        [DllImport("kernel32.dll", EntryPoint = "SetEvent", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetEventNative(NativeHandle handle);

        [DllImport("kernel32.dll", EntryPoint = "ReleaseMutex", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReleaseMutexNative(NativeHandle handle);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandleNative(nint handle);
    }
}
