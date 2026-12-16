using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using Xunit;
using Frame = ReTran.Core.Capture.Frame;

namespace RetranCore.Tests.Hook;

public sealed class HookCaptureSourceTests
{
    private static readonly nint Hwnd = 0x10A3C;
    private static int _nextPid = 1_900_000_000;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Control_AndFrameMaps_UseCheckedGenerationsAndIgnoreStaleMap()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        using var memory = new HookSharedMemory(target, captureFps: 23);
        using var control = NativeControl.Open(pid);

        Assert.Equal("RTHKCTL1", Encoding.ASCII.GetString(control.ReadBytes(0, 8)));
        Assert.Equal(1u, control.U32(8));
        Assert.Equal(256u, control.U32(12));
        Assert.Equal((uint)pid, control.U32(16));
        Assert.Equal(1u, control.U32(20));
        Assert.Equal(Hwnd.ToInt64(), control.I64(24));
        Assert.Equal(1UL, control.U64(32));
        Assert.Contains(control.ReadBytes(40, 16), b => b != 0);
        Assert.Equal(23u, control.U32(56));
        Assert.Equal(0u, control.U32(60));
        Assert.Equal(0u, control.U32(64));
        Assert.Equal(0u, control.U32(68));
        Assert.Equal(0UL, control.U64(80));
        Assert.Equal(0u, control.U32(108));
        Assert.True(control.I64(88) > 0);
        Assert.Equal(0, control.I64(96));
        Assert.Equal(0, control.I32(104));
        Assert.All(control.ReadBytes(168, 88), b => Assert.Equal(0, b));

        control.SetAwaitingFrameMap(2, 2, requiredBytes: 512);
        Assert.Null(memory.ReadLatest());
        Assert.Equal(1UL, control.U64(80));
        Assert.Equal(1u, control.U32(108));

        using (var oldMap = NativeFrameMap.Open(pid, sessionGeneration: 1, frameMapGeneration: 1))
        {
            Assert.Equal(512, oldMap.Length);
            Assert.Equal("RTHKFRM1", Encoding.ASCII.GetString(oldMap.ReadBytes(0, 8)));
            Assert.Equal(1UL, oldMap.U64(16));
            Assert.Equal(control.ReadBytes(40, 16), oldMap.ReadBytes(24, 16));
            Assert.Equal(2u, oldMap.U32(40));
            Assert.Equal(2u, oldMap.U32(44));
            Assert.Equal(8u, oldMap.U32(48));
            Assert.Equal(1u, oldMap.U32(52));
            Assert.Equal(3u, oldMap.U32(56));
            Assert.Equal(64u, oldMap.U32(60));
            Assert.Equal(128UL, oldMap.U64(64));
            Assert.Equal(512UL, oldMap.U64(72));
            for (int slot = 0; slot < 3; slot++)
                Assert.Equal(0u, oldMap.U32(checked(128 + slot * 128 + 8)));

            oldMap.Publish(sequence: 1, timestampQpc: 100, width: 2, height: 2,
                [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]);
            using Frame first = memory.ReadLatest()!;
            Assert.Equal(2, first.Width);
            Assert.Equal(2, first.Height);
            Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, first.Pixels[..8]);

            control.SetResizeRequired(4, 2, requiredBytes: 512);
            Assert.Null(memory.ReadLatest());
            Assert.Equal(2UL, control.U64(80));
            Assert.Equal(1u, control.U32(108));

            oldMap.Publish(sequence: 2, timestampQpc: 200, width: 2, height: 2,
                [1, 2, 3, 255, 1, 2, 3, 255, 1, 2, 3, 255, 1, 2, 3, 255]);
            Assert.Null(memory.ReadLatest());

            using var newMap = NativeFrameMap.Open(pid, sessionGeneration: 1, frameMapGeneration: 2);
            Assert.Equal(512, newMap.Length);
            Assert.Equal(2UL, newMap.U64(16));
            Assert.Equal(4u, newMap.U32(40));
            Assert.Equal(2u, newMap.U32(44));
            Assert.Equal(16u, newMap.U32(48));
            Assert.Equal(128UL, newMap.U64(64));
            byte[] resizedPixels = Enumerable.Repeat((byte)0x5A, 4 * 2 * 4).ToArray();
            newMap.Publish(sequence: 3, timestampQpc: 300, width: 4, height: 2, resizedPixels);
            using Frame resized = memory.ReadLatest()!;
            Assert.Equal(resizedPixels, resized.Pixels);
            Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, first.Pixels[..8]);
        }
    }

    [Fact]
    public void Control_ReattachIncrementsGenerationAndUsesFreshNonce()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        var first = new HookSharedMemory(target);
        using var control = NativeControl.Open(pid);
        byte[] firstNonce = control.ReadBytes(40, 16);
        Assert.Equal(1UL, control.U64(32));
        first.RequestStop();
        first.Dispose();

        using var second = new HookSharedMemory(target);
        Assert.Equal(2UL, control.U64(32));
        Assert.NotEqual(firstNonce, control.ReadBytes(40, 16));
        Assert.Equal(1u, control.U32(20));
        Assert.Equal(0u, control.U32(64));
        Assert.Equal(0UL, control.U64(80));
    }

    [Fact]
    public void Control_InvalidExistingHeader_IsNeverResetBlindly()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        var first = new HookSharedMemory(target);
        using var control = NativeControl.Open(pid);
        first.Dispose();
        control.WriteBytes(0, "CORRUPT!"u8.ToArray());

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => new HookSharedMemory(target));

        Assert.Equal("protocol-error", ex.Reason);
        Assert.Equal("CORRUPT!", Encoding.ASCII.GetString(control.ReadBytes(0, 8)));
    }

    [Fact]
    public async Task Start_IdentityChange_DeniesBeforeMappingOrInjection()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Inspector.Identity = h.Inspector.Identity with { Sha256 = new string('f', 64) };

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => h.Source.Start());

        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(0, h.Fake.CallCount);
        Assert.Equal(0, h.MemoryFactoryCalls);
        h.Dispose();
    }

    [Fact]
    public async Task Start_RevokedBoundPermit_DeniesBeforeMappingOrInjection()
    {
        var h = await Harness.CreateAsync(NextPid());
        await h.Manager.RevokeAsync(new JsonObject { ["permit"] = h.Permit.ToString() }, Ct);

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => h.Source.Start());

        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(0, h.Fake.CallCount);
        Assert.Equal(0, h.MemoryFactoryCalls);
        h.Dispose();
    }

    [Fact]
    public async Task Reader_PublishesOwnedFramesAndCoreHeartbeat()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Fake.Callback = () => h.OpenNative().SetAwaitingFrameMap(2, 2, 512);
        var frames = new List<byte[]>();
        using var arrived = new ManualResetEventSlim(false);
        h.Source.FrameArrived += (_, e) =>
        {
            using (e.Frame)
            {
                frames.Add(e.Frame.Pixels.ToArray());
                long heartbeat = h.Native!.I64(88);
                Assert.True(heartbeat > 0);
            }
            arrived.Set();
        };
        h.Source.Start();
        h.WaitUntil(() => h.Native!.U32(108) == 1);
        using NativeFrameMap frameMap = h.Native!.OpenFrameMap();
        frameMap.Publish(7, 700, 2, 2,
            [37, 67, 97, 255, 74, 134, 194, 255, 111, 201, 35, 255, 148, 12, 132, 255]);

        Assert.True(arrived.Wait(TimeSpan.FromSeconds(2)));
        byte[] pixels = Assert.Single(frames);
        Assert.Equal(new byte[] { 37, 67, 97, 255, 74, 134, 194, 255 }, pixels[..8]);
        h.Dispose();
    }

    [Fact]
    public async Task StopAndDispose_AreBoundedAndReleasePermit()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Source.Start();
        long start = Stopwatch.GetTimestamp();

        h.Source.Stop();
        h.Source.Dispose();
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        Assert.True(elapsedMs < 1_000, $"Stop+Dispose took {elapsedMs} ms");
        Assert.False(h.Source.IsRunning);
        Assert.True(h.Binding.IsReleased);
        Assert.Equal(2u, h.OpenNative().U32(20));
        h.Dispose();
    }

    [Fact]
    public async Task Reader_LateTerminalFailure_RaisesTypedEventOnce()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Fake.Callback = () => h.OpenNative().SetAwaitingFrameMap(2, 2, 512);
        var failures = new List<string>();
        h.Source.Failed += (_, e) => failures.Add(e.Reason);
        h.Source.Start();
        h.WaitUntil(() => h.Native!.U32(108) == 1);

        h.Native!.SetTerminal(status: 2, hresult: unchecked((int)0x887A0005));
        h.WaitUntil(() => failures.Count == 1);
        h.Native.SetTerminal(status: 2, hresult: unchecked((int)0x887A0005));

        Assert.Equal("device-lost", Assert.Single(failures));
        Assert.False(h.Source.IsRunning);
        h.Dispose();
    }

    [Fact]
    public async Task Reader_StaleHookHeartbeat_RaisesHookTimeout()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Fake.Callback = () => h.OpenNative().SetAwaitingFrameMap(2, 2, 512);
        string? reason = null;
        h.Source.Failed += (_, e) => reason = e.Reason;
        h.Source.Start();
        h.WaitUntil(() => h.Native!.U32(108) == 1);
        using NativeFrameMap frameMap = h.Native!.OpenFrameMap();
        frameMap.Publish(1, 100, 2, 2, new byte[16]);
        h.WaitUntil(() => h.Native.U64(112) == 1);
        h.Native.SetHookHeartbeat(Stopwatch.GetTimestamp() - Stopwatch.Frequency * 10);

        h.WaitUntil(() => reason is not null);

        Assert.Equal("hook-timeout", reason);
        h.Dispose();
    }

    [Fact]
    public async Task InjectionTimeout_LateLoadStaysDormant()
    {
        int pid = NextPid();
        var api = new FakeInjectionApi { WaitResult = 0x102 };
        string coreRoot = CreatePackagedDll();
        var injector = new ProcessInjector(api, coreRoot, TimeSpan.FromMilliseconds(10));
        var h = await Harness.CreateAsync(pid, injector);

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => h.Source.Start());

        Assert.Equal("injection-failed", ex.Reason);
        using var control = NativeControl.Open(pid);
        Assert.Equal(0u, control.U32(20));
        Assert.Equal(0u, control.U32(64));
        Assert.Equal(0UL, control.U64(112));
        // A late DLL worker must observe Disabled and therefore never publish a frame.
        if (control.U32(20) == 1)
            control.SetAwaitingFrameMap(2, 2, 512);
        Assert.Equal(0UL, control.U64(112));
        Assert.True(api.CloseCount >= 2);
        Assert.Equal(0, api.FreeLibraryCalls);
        h.Dispose();
    }

    [Fact]
    public async Task Start_InjectorFailure_DisablesControlAndDoesNotStartReader()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Fake.Exception = new HookCaptureException("injection-failed", "injected failure");

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => h.Source.Start());

        Assert.Equal("injection-failed", ex.Reason);
        Assert.False(h.Source.IsRunning);
        Assert.Equal(0u, h.OpenNative().U32(20));
        h.Dispose();
    }

    [Fact]
    public void ProcessInjector_FullPathWriteFailure_CleansEveryHandleWithoutFreeLibrary()
    {
        var api = new FakeInjectionApi { WriteSucceeds = false };
        string coreRoot = CreatePackagedDll();
        var injector = new ProcessInjector(api, coreRoot, TimeSpan.FromMilliseconds(10));
        int pid = NextPid();
        using var manager = new HookSessionManager(new FakeInspector(pid), new FakeInjector(), TimeProvider.System);
        Guid permit = AuthorizeAsync(manager, pid).GetAwaiter().GetResult();
        using HookPermitBinding binding = manager.BindAsync(new HookTarget(pid, Hwnd), permit, Ct).GetAwaiter().GetResult();

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => injector.Inject(binding));

        Assert.Equal("injection-failed", ex.Reason);
        string expected = Path.Combine(coreRoot, "native", "retran_hook.dll");
        Assert.True(Path.IsPathFullyQualified(expected));
        Assert.Equal(expected + "\0", Encoding.Unicode.GetString(api.WrittenBytes!));
        Assert.True(api.CloseCount >= 1);
        Assert.Equal(1, api.VirtualFreeCount);
        Assert.Equal(0, api.CreateThreadCalls);
        Assert.Equal(0, api.FreeLibraryCalls);
    }

    [Fact]
    public async Task PrepareSource_BindsWithoutInjectingAndSourceOwnsBinding()
    {
        int pid = NextPid();
        var inspector = new FakeInspector(pid);
        var injector = new FakeInjector();
        using var manager = new HookSessionManager(inspector, injector, TimeProvider.System);
        Guid permit = await AuthorizeAsync(manager, pid);

        ICaptureSource prepared = await manager.PrepareSourceAsync(new HookTarget(pid, Hwnd), permit, Ct);

        Assert.IsType<HookCaptureSource>(prepared);
        Assert.Equal(0, injector.CallCount);
        Assert.Equal(2, inspector.CallCount); // authorize + bind only; no final Start revalidation yet
        prepared.Dispose();
    }

    private static int NextPid() => Interlocked.Increment(ref _nextPid);

    private static string CreatePackagedDll()
    {
        string root = Path.Combine(Path.GetTempPath(), "opencode", "retran-hook-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "native"));
        File.WriteAllBytes(Path.Combine(root, "native", "retran_hook.dll"), [0x4D, 0x5A]);
        return root;
    }

    private static async Task<Guid> AuthorizeAsync(HookSessionManager manager, int pid)
    {
        JsonNode result = (await manager.AuthorizeAsync(new JsonObject
        {
            ["processId"] = pid,
            ["hwnd"] = $"0x{Hwnd:X}",
        }, Ct))!;
        return Guid.Parse(result["permit"]!.GetValue<string>());
    }

    private static void WaitUntil(Func<bool> condition, string? message = null)
    {
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException(message ?? "Condition was not reached within three seconds.");
            Thread.Sleep(5);
        }
    }

    private sealed class Harness : IDisposable
    {
        private Harness(int pid, IHookInjector injector)
        {
            Pid = pid;
            Inspector = new FakeInspector(pid);
            Injector = injector;
            Manager = new HookSessionManager(Inspector, injector, TimeProvider.System);
            Timing = new HookCaptureTiming
            {
                PollInterval = TimeSpan.FromMilliseconds(5),
                HeartbeatTimeout = TimeSpan.FromMilliseconds(100),
                BootstrapTimeout = TimeSpan.FromSeconds(2),
                StopTimeout = TimeSpan.FromMilliseconds(300),
            };
        }

        public int Pid { get; }
        public FakeInspector Inspector { get; }
        public IHookInjector Injector { get; }
        public HookSessionManager Manager { get; }
        public FakeInjector Fake { get; private set; } = null!;
        public HookCaptureTiming Timing { get; }
        public Guid Permit { get; private set; }
        public HookPermitBinding Binding { get; private set; } = null!;
        public HookCaptureSource Source { get; private set; } = null!;
        public NativeControl? Native { get; private set; }
        public int MemoryFactoryCalls { get; private set; }

        public static async Task<Harness> CreateAsync(int pid, IHookInjector? injector = null)
        {
            var h = new Harness(pid, injector ?? new FakeInjector());
            h.Fake = h.Injector as FakeInjector ?? new FakeInjector();
            h.Permit = await AuthorizeAsync(h.Manager, pid);
            h.Binding = await h.Manager.BindAsync(new HookTarget(pid, Hwnd), h.Permit, Ct);
            h.Source = new HookCaptureSource(h.Binding, h.Injector, (target, fps) =>
            {
                h.MemoryFactoryCalls++;
                var memory = new HookSharedMemory(target, fps);
                h.OpenNative(); // Keep an independent view alive for post-disable assertions.
                return memory;
            }, h.Timing);
            return h;
        }

        public NativeControl OpenNative() => Native ??= NativeControl.Open(Pid);

        public void WaitUntil(Func<bool> condition) => HookCaptureSourceTests.WaitUntil(condition);

        public void Dispose()
        {
            Source.Dispose();
            Native?.Dispose();
            Manager.Dispose();
        }
    }

    private sealed class FakeInspector(int pid) : IHookProcessInspector
    {
        public int Pid { get; } = pid;
        public int CallCount { get; private set; }
        public HookProcessIdentity Identity { get; set; } = new(
            pid, Hwnd, @"C:\Games\Fixture\d3d11_fixture.exe",
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "d3d11_fixture.exe");

        public Task<HookProcessInspection> InspectAsync(int processId, nint hwnd, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(new HookProcessInspection(Identity, new FakeLease()));
        }
    }

    private sealed class FakeLease : IHookProcessLease
    {
        public bool HasExited => false;
        public void Dispose() { }
    }

    private sealed class FakeInjector : IHookInjector
    {
        public int CallCount { get; private set; }
        public Action? Callback { get; set; }
        public Exception? Exception { get; set; }

        public void Inject(HookPermitBinding binding)
        {
            CallCount++;
            if (Exception is not null) throw Exception;
            Callback?.Invoke();
        }
    }

    private sealed class FakeInjectionApi : IHookInjectionApi
    {
        private int _nextHandle = 100;
        public int LastError => 5;
        public uint WaitResult { get; set; }
        public bool WriteSucceeds { get; set; } = true;
        public int CloseCount { get; private set; }
        public int VirtualFreeCount { get; private set; }
        public int CreateThreadCalls { get; private set; }
        public int FreeLibraryCalls { get; }
        public byte[]? WrittenBytes { get; private set; }

        public nint OpenProcess(uint access, bool inherit, uint processId) => ++_nextHandle;
        public nint VirtualAllocEx(nint process, nint address, nuint size, uint type, uint protect) => ++_nextHandle;

        public bool WriteProcessMemory(nint process, nint address, byte[] buffer, out nuint written)
        {
            WrittenBytes = buffer;
            written = WriteSucceeds ? (nuint)buffer.Length : 0;
            return WriteSucceeds;
        }

        public nint CreateRemoteThread(nint process, nint startAddress, nint parameter, out uint threadId)
        {
            CreateThreadCalls++;
            threadId = 42;
            return ++_nextHandle;
        }

        public uint WaitForSingleObject(nint handle, uint milliseconds) => WaitResult;

        public bool GetExitCodeThread(nint thread, out uint exitCode)
        {
            exitCode = 1;
            return true;
        }

        public bool VirtualFreeEx(nint process, nint address)
        {
            VirtualFreeCount++;
            return true;
        }

        public bool CloseHandle(nint handle)
        {
            CloseCount++;
            return true;
        }

        public nint GetModuleHandleW(string moduleName) => 500;
        public nint GetProcAddress(nint module, string procName) => 501;
    }

    private sealed class NativeControl : IDisposable
    {
        private readonly MemoryMappedFile _mapping;
        internal readonly MemoryMappedViewAccessor _view;
        private readonly EventWaitHandle _event;

        private NativeControl(MemoryMappedFile mapping, MemoryMappedViewAccessor view, EventWaitHandle @event)
        {
            _mapping = mapping;
            _view = view;
            _event = @event;
        }

        public static NativeControl Open(int pid)
        {
            var mapping = MemoryMappedFile.OpenExisting($@"Local\ReTran.Hook.Control.V1.{pid}", MemoryMappedFileRights.ReadWrite);
            return new NativeControl(mapping, mapping.CreateViewAccessor(0, 256, MemoryMappedFileAccess.ReadWrite),
                EventWaitHandle.OpenExisting($@"Local\ReTran.Hook.ControlEvent.V1.{pid}"));
        }

        public byte[] ReadBytes(int offset, int count)
        {
            byte[] bytes = new byte[count];
            _view.ReadArray(offset, bytes, 0, count);
            return bytes;
        }

        public uint U32(int offset) => _view.ReadUInt32(offset);
        public int I32(int offset) => _view.ReadInt32(offset);
        public ulong U64(int offset) => _view.ReadUInt64(offset);
        public long I64(int offset) => _view.ReadInt64(offset);
        public void WriteBytes(int offset, byte[] bytes) => _view.WriteArray(offset, bytes, 0, bytes.Length);

        public void SetAwaitingFrameMap(uint width, uint height, ulong requiredBytes)
        {
            _view.Write(60, 1u);
            _view.Write(72, width);
            _view.Write(76, height);
            _view.Write(160, requiredBytes);
            SetHookHeartbeat(Stopwatch.GetTimestamp());
            _view.Write(64, 1u);
            _event.Set();
        }

        public void SetResizeRequired(uint width, uint height, ulong requiredBytes)
        {
            _view.Write(108, 0u);
            _view.Write(72, width);
            _view.Write(76, height);
            _view.Write(160, requiredBytes);
            SetHookHeartbeat(Stopwatch.GetTimestamp());
            _view.Write(64, 3u);
            _event.Set();
        }

        public void SetHookHeartbeat(long value)
        {
            _view.Write(96, value);
            _event.Set();
        }

        public void SetTerminal(uint status, int hresult)
        {
            _view.Write(104, hresult);
            _view.Write(68, status);
            _view.Write(64, 5u);
            _view.Write(20, 0u);
            _event.Set();
        }

        public NativeFrameMap OpenFrameMap()
        {
            var map = NativeFrameMap.Open(unchecked((int)U32(16)), U64(32), U64(80));
            map._control = this;
            return map;
        }

        public void Dispose()
        {
            _event.Dispose();
            _view.Dispose();
            _mapping.Dispose();
        }
    }

    private sealed class NativeFrameMap : IDisposable
    {
        private readonly MemoryMappedFile _mapping;
        internal readonly MemoryMappedViewAccessor _view;
        private readonly EventWaitHandle _event;
        private readonly ulong _slotStride;
        internal NativeControl? _control;

        private NativeFrameMap(MemoryMappedFile mapping, MemoryMappedViewAccessor view, EventWaitHandle @event)
        {
            _mapping = mapping;
            _view = view;
            _event = @event;
            Length = checked((int)_view.ReadUInt64(72));
            _slotStride = _view.ReadUInt64(64);
        }

        public int Length { get; }

        public static NativeFrameMap Open(int pid, ulong sessionGeneration, ulong frameMapGeneration)
        {
            string suffix = $"{pid}.{sessionGeneration}.{frameMapGeneration}";
            var mapping = MemoryMappedFile.OpenExisting($@"Local\ReTran.Hook.Frames.V1.{suffix}", MemoryMappedFileRights.ReadWrite);
            var view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            return new NativeFrameMap(mapping, view,
                EventWaitHandle.OpenExisting($@"Local\ReTran.Hook.FrameEvent.V1.{suffix}"));
        }

        public uint U32(int offset) => _view.ReadUInt32(offset);
        public ulong U64(int offset) => _view.ReadUInt64(offset);

        public byte[] ReadBytes(int offset, int count)
        {
            byte[] bytes = new byte[count];
            _view.ReadArray(offset, bytes, 0, count);
            return bytes;
        }

        public void Publish(ulong sequence, long timestampQpc, uint width, uint height, byte[] pixels)
        {
            int slot = checked((int)((sequence - 1) % 3));
            int header = checked(128 + slot * (int)_slotStride);
            Assert.Equal(0u, _view.ReadUInt32(header + 8));
            _view.Write(header + 8, 1u);
            _view.Write(header, sequence);
            _view.Write(header + 12, 1u);
            _view.Write(header + 16, width);
            _view.Write(header + 20, height);
            _view.Write(header + 24, checked(width * 4));
            _view.Write(header + 28, checked((uint)pixels.Length));
            _view.Write(header + 32, timestampQpc);
            _view.Write(header + 40, 64UL);
            _view.WriteArray(header + 48, new byte[16], 0, 16);
            _view.WriteArray(header + 64, pixels, 0, pixels.Length);
            Thread.MemoryBarrier();
            _view.Write(header + 8, 2u);
            _control?._view.Write(112, sequence);
            _event.Set();
        }

        public void Dispose()
        {
            _event.Dispose();
            _view.Dispose();
            _mapping.Dispose();
        }
    }
}
