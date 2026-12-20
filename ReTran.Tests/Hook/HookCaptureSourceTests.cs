using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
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
    public void ResizeBeyondCapacity_UsesNewGeneration()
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
        Assert.Equal(0UL, control.U64(168));
        Assert.Equal(0UL, control.U64(176));
        Assert.All(control.ReadBytes(184, 72), b => Assert.Equal(0, b));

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
            control.SetBackendState(4);
        }
    }

    [Fact]
    public void FrameMapPublication_RevalidatesNativeResizeBeforePublishingStaleMap()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        NativeControl? control = null;
        bool resized = false;
        try
        {
            using var memory = new HookSharedMemory(target, beforeFrameMapPublish: snapshot =>
            {
                if (resized) return;
                Assert.Equal(2u, snapshot.RequiredWidth);
                Assert.Equal(2u, snapshot.RequiredHeight);
                control!.SetResizeRequired(4, 4, requiredBytes: 512);
                resized = true;
            });
            try
            {
                control = NativeControl.Open(pid);
                control.SetAwaitingFrameMap(2, 2, requiredBytes: 512);

                Assert.Null(memory.ReadLatest());
                Assert.True(resized);
                Assert.Equal(0UL, control.U64(80));
                Assert.Equal(0u, control.U32(108));

                Assert.Null(memory.ReadLatest());
                Assert.Equal(1UL, control.U64(80));
                Assert.Equal(1u, control.U32(108));
                Assert.Equal(4u, control.U32(72));
                Assert.Equal(4u, control.U32(76));
                Assert.Equal(512UL, control.U64(160));
                control.SetBackendState(4);
                Assert.Equal(4u, control.U32(64));
                HookControlSnapshot observed = memory.ReadControl();
                Assert.Equal(4u, observed.BackendState);
                memory.RequestStop();
                Assert.Equal(2u, control.U32(20));
            }
            finally
            {
                control?.SetBackendState(4);
            }
        }
        finally
        {
            control?.Dispose();
        }
    }

    [Theory]
    [InlineData(3841, 2160)]
    [InlineData(3840, 2161)]
    public void Control_OversizeGeometry_ReturnsTypedProtocolErrorBeforeMapping(uint width, uint height)
    {
        int pid = NextPid();
        using var memory = new HookSharedMemory(new HookTarget(pid, Hwnd));
        using var control = NativeControl.Open(pid);
        control.SetAwaitingFrameMap(width, height, requiredBytes: 100_000_001);

        try
        {
            HookCaptureException ex = Assert.Throws<HookCaptureException>(() => memory.ReadLatest());

            Assert.Equal("protocol-error", ex.Reason);
            Assert.Equal(0UL, control.U64(80));
            Assert.Equal(0u, control.U32(108));
        }
        finally
        {
            control.SetBackendState(4);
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
        control.SetBackendState(4);
        first.Dispose();

        using var second = new HookSharedMemory(target);
        Assert.Equal(2UL, control.U64(32));
        Assert.NotEqual(firstNonce, control.ReadBytes(40, 16));
        Assert.Equal(1u, control.U32(20));
        Assert.Equal(0u, control.U32(64));
        Assert.Equal(0UL, control.U64(80));
        control.SetBackendState(4);
    }

    [Fact]
    public void Control_MetricsExtension_ReattachAccepted()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        var first = new HookSharedMemory(target);
        using var control = NativeControl.Open(pid);
        control.SetBackendState(4);
        first.Dispose();
        control.WriteU64(168, 3);
        control.WriteU64(176, 5);

        using var second = new HookSharedMemory(target);

        Assert.Equal(2UL, control.U64(32));
        Assert.Equal(0UL, control.U64(168));
        Assert.Equal(0UL, control.U64(176));
        control.SetBackendState(4);
    }

    [Fact]
    public void Control_NonzeroMetricsReservedTail_IsRejected()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        var first = new HookSharedMemory(target);
        using var control = NativeControl.Open(pid);
        control.SetBackendState(4);
        first.Dispose();
        control.WriteU64(184, 1);

        Assert.Throws<HookCaptureException>(() => new HookSharedMemory(target));
    }

    [Fact]
    public void Control_InvalidExistingHeader_IsNeverResetBlindly()
    {
        int pid = NextPid();
        var target = new HookTarget(pid, Hwnd);
        var first = new HookSharedMemory(target);
        using var control = NativeControl.Open(pid);
        control.SetBackendState(4);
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
    public async Task Start_NonDefaultCaptureFps_ReachesControlOffset56()
    {
        var h = await Harness.CreateAsync(NextPid(), expectedCaptureFps: 23);
        h.Fake.Callback = () => h.OpenNative().SetBackendState(4);

        h.Source.Start();

        Assert.Equal(23u, h.OpenNative().U32(56));
        h.Dispose();
    }

    [Fact]
    public async Task StopAndDispose_AreBoundedAndReleasePermit()
    {
        var h = await Harness.CreateAsync(NextPid());
        h.Fake.Callback = () => h.OpenNative().SetBackendState(4);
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
        var frames = new List<byte[]>();
        h.Source.FrameArrived += (_, e) => { using (e.Frame) frames.Add(e.Frame.Pixels); };

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => h.Source.Start());

        Assert.Equal("injection-failed", ex.Reason);
        using var control = NativeControl.Open(pid);
        Assert.Equal(0u, control.U32(20));
        Assert.Equal(0u, control.U32(64));
        Assert.Equal(0UL, control.U64(112));
        Assert.Equal(0, api.VirtualFreeCount);

        // Complete the preserved remote-thread call asynchronously after timeout. The fake worker
        // uses the actual control mapping; the source subscription is the consumer tripwire.
        Task lateLoad = Task.Run(async () =>
        {
            await Task.Delay(25, Ct);
            string expected = Path.Combine(coreRoot, "native", "retran_hook.dll") + "\0";
            Assert.Equal(expected, Encoding.Unicode.GetString(api.WrittenBytes!));
            if (control.U32(20) == 1)
            {
                control.SetAwaitingFrameMap(2, 2, 512);
                control.OpenFrameMap().Publish(1, 100, 2, 2, new byte[16]);
            }
        });
        await lateLoad;
        Assert.Equal(0UL, control.U64(112));
        Assert.Empty(frames);
        Assert.Equal(0, api.VirtualFreeCount);
        Assert.True(api.CloseCount >= 1);
        Assert.Equal(0, api.FreeLibraryCalls);

        // The late worker observes Disabled before its first enable and acknowledges Dormant.
        control.SetBackendState(4);
        h.Dispose();
        using (var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{pid}"))
        {
            WaitUntil(() =>
            {
                bool free = probe.WaitOne(0);
                if (free) probe.ReleaseMutex();
                return free;
            }, "late-worker cleanup retained the session mutex", timeoutSeconds: 10);
        }
        using var reattached = new HookSharedMemory(new HookTarget(pid, Hwnd));
        Assert.Equal(2UL, control.U64(32));
        control.SetBackendState(4);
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
        Assert.Equal(0, api.CloseCount);
        Assert.Equal(1, api.VirtualFreeCount);
        Assert.Equal(0, api.CreateThreadCalls);
        Assert.Equal(0, api.FreeLibraryCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_PermitOrIdentityChangeWhileMemoryBlocked_DeniesWithoutInjector(bool revoke)
    {
        var h = await Harness.CreateAsync(NextPid());
        h.MemoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.ReleaseMemory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task start = Task.Run(() => h.Source.Start());
        await h.MemoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);

        if (revoke)
            await h.Manager.RevokeAsync(new JsonObject { ["permit"] = h.Permit.ToString() }, Ct);
        else
            h.Inspector.Identity = h.Inspector.Identity with { Sha256 = new string('f', 64) };
        h.ReleaseMemory.SetResult();

        HookCaptureException ex = await Assert.ThrowsAsync<HookCaptureException>(() => start);
        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(0, h.Fake.CallCount);
        h.Dispose();
    }

    [Fact]
    public async Task Reattach_ZeroHeartbeatInitializing_WaitsForDormantBeforeReset()
    {
        int pid = NextPid();
        using var control = NativeControl.CreateAbandoned(pid, backendState: 0);
        Task<HookSharedMemory> reattach = Task.Run(() => new HookSharedMemory(new HookTarget(pid, Hwnd)));
        try
        {
            Thread.Sleep(100);
            Assert.False(reattach.IsCompleted);
            Assert.Equal(0u, control.U32(20));
            Assert.Equal(7UL, control.U64(32));
            byte[] oldNonce = control.ReadBytes(40, 16);

            control.SetBackendState(4);
            using HookSharedMemory memory = await reattach.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.Equal(8UL, control.U64(32));
            Assert.NotEqual(oldNonce, control.ReadBytes(40, 16));
            control.SetBackendState(4);
        }
        finally
        {
            control.SetBackendState(4);
            if (reattach.IsCompletedSuccessfully) (await reattach).Dispose();
        }
    }

    [Fact]
    public void Reattach_DisableTimeout_LeavesOldGenerationAndNonceIntact()
    {
        int pid = NextPid();
        using var control = NativeControl.CreateAbandoned(pid, backendState: 2);
        byte[] oldNonce = control.ReadBytes(40, 16);

        HookCaptureException ex = Assert.Throws<HookCaptureException>(
            () => new HookSharedMemory(new HookTarget(pid, Hwnd)));

        Assert.Equal("hook-timeout", ex.Reason);
        Assert.Equal(7UL, control.U64(32));
        Assert.Equal(oldNonce, control.ReadBytes(40, 16));
        control.SetBackendState(4); // Let the retained cleanup owner finish after the assertion.
    }

    [Fact]
    public async Task StopDuringReadback_WaitsForNativeQuiescenceAndBlocksLatePublication()
    {
        var h = await Harness.CreateAsync(NextPid(), heartbeatTimeout: TimeSpan.FromSeconds(10));
        h.Fake.Callback = () => h.OpenNative().SetAwaitingFrameMap(2, 2, 512);
        int frameCount = 0;
        h.Source.FrameArrived += (_, e) => { e.Frame.Dispose(); Interlocked.Increment(ref frameCount); };
        h.Source.Start();
        h.WaitUntil(() => h.Native!.U32(108) == 1);
        using NativeFrameMap map = h.Native!.OpenFrameMap();
        map.Publish(1, 100, 2, 2, new byte[16]);
        h.WaitUntil(() => frameCount == 1);
        h.Native.SetBackendState(2);

        Task stop = Task.Run(() => h.Source.Stop());
        Thread.Sleep(50);
        Assert.False(stop.IsCompleted);
        h.Native.SetBackendState(4);
        await stop.WaitAsync(TimeSpan.FromSeconds(2), Ct);

        ulong latest = h.Native.U64(112);
        if (h.Native.U32(20) == 1) map.Publish(2, 200, 2, 2, new byte[16]);
        Assert.Equal(latest, h.Native.U64(112));
        Assert.Equal(1, frameCount);
        h.Dispose();
    }

    [Fact]
    public void DisposeTimeout_RetainsCleanupOwnerUntilNativeDormant()
    {
        int pid = NextPid();
        var memory = new HookSharedMemory(new HookTarget(pid, Hwnd));
        using var control = NativeControl.Open(pid);
        control.SetBackendState(2);

        HookCaptureException ex = Assert.Throws<HookCaptureException>(memory.Dispose);

        Assert.Equal("hook-timeout", ex.Reason);
        using var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{pid}");
        bool acquired = probe.WaitOne(0);
        if (acquired) probe.ReleaseMutex();
        Assert.False(acquired, "Mutex was released before native quiescence.");
        control.SetBackendState(4);
        // Cover the production 2-second timeout plus full-suite scheduling headroom.
        WaitUntil(() =>
        {
            bool free = probe.WaitOne(0);
            if (free) probe.ReleaseMutex();
            return free;
        }, "Cleanup owner did not release after Dormant acknowledgement.", timeoutSeconds: 10);
    }

    [Fact]
    public void DuplicateSession_MutexWaitFailure_ReturnsTypedDenialWithoutEventRace()
    {
        int pid = NextPid();
        using var blocker = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{pid}");
        Assert.True(blocker.WaitOne(0));
        try
        {
            HookCaptureException ex = Assert.Throws<HookCaptureException>(
                () => new HookSharedMemory(new HookTarget(pid, Hwnd)));
            Assert.Equal("consent-denied", ex.Reason);
        }
        finally
        {
            blocker.ReleaseMutex();
        }
    }

    [Fact]
    public void ProcessInjector_RevocationImmediatelyBeforeRemoteThread_DeniesAndCleans()
    {
        var api = new FakeInjectionApi();
        string coreRoot = CreatePackagedDll();
        var injector = new ProcessInjector(api, coreRoot, TimeSpan.FromMilliseconds(10));
        int pid = NextPid();
        using var manager = new HookSessionManager(new FakeInspector(pid), new FakeInjector(), TimeProvider.System);
        Guid permit = AuthorizeAsync(manager, pid).GetAwaiter().GetResult();
        using HookPermitBinding binding = manager.BindAsync(new HookTarget(pid, Hwnd), permit, Ct).GetAwaiter().GetResult();
        api.AfterWrite = () => manager.RevokeAsync(
            new JsonObject { ["permit"] = permit.ToString() }, Ct).GetAwaiter().GetResult();

        HookCaptureException ex = Assert.Throws<HookCaptureException>(() => injector.Inject(binding));

        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(0, api.CreateThreadCalls);
        Assert.Equal(0, api.VirtualFreeCount);
        Assert.Equal(0, api.CloseCount);
    }

    [Fact]
    public void ProcessInjector_ExitBeforeInjection_NeverAllocatesWritesOrThreadsIntoReplacement()
    {
        var api = new FakeInjectionApi();
        string coreRoot = CreatePackagedDll();
        var injector = new ProcessInjector(api, coreRoot, TimeSpan.FromMilliseconds(10));
        int pid = NextPid();
        var inspector = new FakeInspector(pid);
        using var manager = new HookSessionManager(inspector, new FakeInjector(), TimeProvider.System);
        Guid permit = AuthorizeAsync(manager, pid).GetAwaiter().GetResult();
        using HookPermitBinding binding = manager.BindAsync(new HookTarget(pid, Hwnd), permit, Ct).GetAwaiter().GetResult();
        inspector.Leases[0].HasExited = true;

        Assert.Throws<HookCaptureException>(() => injector.Inject(binding));

        Assert.Equal(0, api.VirtualAllocCalls);
        Assert.Equal(0, api.WriteCalls);
        Assert.Equal(0, api.CreateThreadCalls);
    }

    [Fact]
    public void ProcessInjector_ExitAfterAllocation_NeverWritesOrThreadsIntoReplacement()
    {
        var api = new FakeInjectionApi();
        string coreRoot = CreatePackagedDll();
        var injector = new ProcessInjector(api, coreRoot, TimeSpan.FromMilliseconds(10));
        int pid = NextPid();
        var inspector = new FakeInspector(pid);
        using var manager = new HookSessionManager(inspector, new FakeInjector(), TimeProvider.System);
        Guid permit = AuthorizeAsync(manager, pid).GetAwaiter().GetResult();
        using HookPermitBinding binding = manager.BindAsync(new HookTarget(pid, Hwnd), permit, Ct).GetAwaiter().GetResult();
        api.AfterAllocate = () => inspector.Leases[0].HasExited = true;

        Assert.Throws<HookCaptureException>(() => injector.Inject(binding));

        Assert.Equal(0, api.WriteCalls);
        Assert.Equal(0, api.CreateThreadCalls);
    }

    [Fact]
    public async Task Stop_NativeNeverAcknowledges_ReaderReportsTimeoutOnceAndRetainsCleanupOwner()
    {
        var h = await Harness.CreateAsync(NextPid(), heartbeatTimeout: TimeSpan.FromSeconds(10));
        h.AutoAcknowledgeStop = false;
        h.Fake.Callback = () =>
        {
            h.OpenNative().SetBackendState(2);
            h.Native!.SetHookHeartbeat(Stopwatch.GetTimestamp());
        };
        var failures = new List<string>();
        h.Source.Failed += (_, e) => failures.Add(e.Reason);
        h.Source.Start();

        h.Source.Stop();
        h.WaitUntil(() => failures.Count == 1);

        Assert.Equal("hook-timeout", Assert.Single(failures));
        using var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{h.Pid}");
        bool acquired = probe.WaitOne(0);
        if (acquired) probe.ReleaseMutex();
        Assert.False(acquired, "Reader timeout released the session mutex before acknowledgement.");
        h.Native!.SetBackendState(4);
        WaitUntil(() =>
        {
            bool free = probe.WaitOne(0);
            if (free) probe.ReleaseMutex();
            return free;
        }, "Cleanup owner did not finish after Dormant acknowledgement.");
        h.Dispose();
    }

    [Fact]
    public async Task DisposeTimeout_ProcessExit_ReleasesCleanupOwnerWithoutReinjection()
    {
        var h = await Harness.CreateAsync(NextPid(), heartbeatTimeout: TimeSpan.FromSeconds(10));
        h.AutoAcknowledgeStop = false;
        h.Fake.Callback = () =>
        {
            h.OpenNative().SetBackendState(2);
            h.Native!.SetHookHeartbeat(Stopwatch.GetTimestamp());
        };
        try
        {
            h.Source.Start();
            var lease = (FakeLease)h.Binding.ProcessLease!;
            h.Source.Stop();
            using var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{h.Pid}");
            bool acquiredBeforeExit = probe.WaitOne(0);
            if (acquiredBeforeExit) probe.ReleaseMutex();
            Assert.False(acquiredBeforeExit, "Ordinary timeout released the cleanup owner early.");

            lease.HasExited = true;

            WaitUntil(() =>
            {
                bool acquired = probe.WaitOne(0);
                if (acquired) probe.ReleaseMutex();
                return acquired && h.Binding.IsReleased && lease.DisposeCount == 1;
            }, "Process exit did not release the retained cleanup owner.", timeoutSeconds: 10);
            Assert.True(h.Binding.IsReleased);
            Assert.Equal(1, lease.DisposeCount);
            Assert.Equal(1, h.Fake.CallCount);
        }
        finally
        {
            h.Native?.SetBackendState(4);
            h.Dispose();
        }
    }

    [Fact]
    public void Dispose_OwnerDelayedBeforeWait_TransfersEventLifetimeUntilCompletion()
    {
        int pid = NextPid();
        using var gate = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var memory = new HookSharedMemory(new HookTarget(pid, Hwnd), beforeMutexWait: () =>
        {
            entered.SetResult();
            gate.Wait();
        });
        using var control = NativeControl.Open(pid);
        control.SetBackendState(4);
        Assert.True(entered.Task.Wait(TimeSpan.FromSeconds(2)));
        Exception? failure;
        try
        {
            failure = Record.Exception(memory.Dispose);
        }
        finally
        {
            gate.Set();
        }

        Assert.Equal("hook-timeout", Assert.IsType<HookCaptureException>(failure).Reason);
        using var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{pid}");
        WaitUntil(() =>
        {
            bool free = probe.WaitOne(0);
            if (free) probe.ReleaseMutex();
            return free;
        }, "Delayed owner did not release after the wait gate opened.");
        // Reaching this assertion without a reader/owner ObjectDisposedException proves the event
        // remained alive until the delayed Wait and mutex release had both completed.
        Assert.True(control.U64(32) > 0);
    }

    [Fact]
    public async Task PrepareSource_BindsWithoutInjectingAndSourceOwnsBinding()
    {
        int pid = NextPid();
        var inspector = new FakeInspector(pid);
        var injector = new FakeInjector();
        using var manager = new HookSessionManager(inspector, injector, TimeProvider.System);
        Guid permit = await AuthorizeAsync(manager, pid);

        ICaptureSource prepared = await manager.PrepareSourceAsync(new HookTarget(pid, Hwnd), permit, 10, Ct);

        Assert.IsType<HookCaptureSource>(prepared);
        Assert.Equal(0, injector.CallCount);
        Assert.Equal(2, inspector.CallCount); // authorize + bind only; no final Start revalidation yet
        prepared.Dispose();
    }

    [Fact]
    public async Task Restart_DoesNotStackHooks()
    {
        int pid = NextPid();
        var first = new HookSharedMemory(new HookTarget(pid, Hwnd));
        using var control = NativeControl.Open(pid);
        control.SetBackendState(4);
        first.Dispose();

        var h = await Harness.CreateAsync(pid);
        try
        {
            h.Source.Start();

            Assert.Equal(0, h.Fake.CallCount);
            Assert.Equal(2UL, h.OpenNative().U64(32));
        }
        finally
        {
            h.Native?.SetBackendState(4);
            h.Dispose();
        }
    }

    [Fact]
    public async Task GameExit_CleansSource()
    {
        var h = await Harness.CreateAsync(NextPid(), heartbeatTimeout: TimeSpan.FromSeconds(10));
        string? reason = null;
        h.Source.Failed += (_, e) => reason = e.Reason;
        h.Fake.Callback = () =>
        {
            h.OpenNative().SetBackendState(2);
            h.Native!.SetHookHeartbeat(Stopwatch.GetTimestamp());
        };
        try
        {
            h.Source.Start();
            ((FakeLease)h.Binding.ProcessLease!).HasExited = true;

            h.WaitUntil(() => !h.Source.IsRunning);
            using var probe = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{h.Pid}");
            h.WaitUntil(() =>
            {
                bool acquired = probe.WaitOne(0);
                if (acquired) probe.ReleaseMutex();
                return acquired;
            });
            Assert.Equal("hook-timeout", reason);
            Assert.Equal(1, h.Fake.CallCount);
        }
        finally
        {
            h.Native?.SetBackendState(4);
            h.Dispose();
        }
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

    private static void WaitUntil(Func<bool> condition, string? message = null, int timeoutSeconds = 3)
    {
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * timeoutSeconds;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException(message ?? $"Condition was not reached within {timeoutSeconds} seconds.");
            Thread.Sleep(5);
        }
    }

    private sealed class Harness : IDisposable
    {
        private Harness(int pid, IHookInjector injector, TimeSpan? heartbeatTimeout)
        {
            Pid = pid;
            Inspector = new FakeInspector(pid);
            Injector = injector;
            Manager = new HookSessionManager(Inspector, injector, TimeProvider.System);
            Timing = new HookCaptureTiming
            {
                PollInterval = TimeSpan.FromMilliseconds(5),
                HeartbeatTimeout = heartbeatTimeout ?? TimeSpan.FromMilliseconds(100),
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
        public TaskCompletionSource? MemoryEntered { get; set; }
        public TaskCompletionSource? ReleaseMemory { get; set; }
        public bool AutoAcknowledgeStop { get; set; } = true;
        public int MemoryFactoryCalls { get; private set; }

        public static async Task<Harness> CreateAsync(
            int pid, IHookInjector? injector = null, TimeSpan? heartbeatTimeout = null,
            int expectedCaptureFps = 10)
        {
            var h = new Harness(pid, injector ?? new FakeInjector(), heartbeatTimeout);
            h.Fake = h.Injector as FakeInjector ?? new FakeInjector();
            h.Permit = await AuthorizeAsync(h.Manager, pid);
            h.Binding = await h.Manager.BindAsync(new HookTarget(pid, Hwnd), h.Permit, Ct);
            h.Source = new HookCaptureSource(h.Binding, h.Injector, (target, fps) =>
            {
                h.MemoryFactoryCalls++;
                Assert.Equal(expectedCaptureFps, fps);
                var memory = new HookSharedMemory(target, fps);
                h.OpenNative(); // Keep an independent view alive for post-disable assertions.
                h.MemoryEntered?.TrySetResult();
                h.ReleaseMemory?.Task.GetAwaiter().GetResult();
                return memory;
            }, h.Timing, expectedCaptureFps);
            return h;
        }

        public NativeControl OpenNative() => Native ??= NativeControl.Open(Pid);

        public void WaitUntil(Func<bool> condition) => HookCaptureSourceTests.WaitUntil(condition);

        public void Dispose()
        {
            if (AutoAcknowledgeStop) Native?.SetBackendState(4);
            Source.Dispose();
            Native?.Dispose();
            Manager.Dispose();
        }
    }

    private sealed class FakeInspector(int pid) : IHookProcessInspector
    {
        public int Pid { get; } = pid;
        public int CallCount { get; private set; }
        public List<FakeLease> Leases { get; } = [];
        public HookProcessIdentity Identity { get; set; } = new(
            pid, Hwnd, @"C:\Games\Fixture\d3d11_fixture.exe",
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "d3d11_fixture.exe");

        public Task<HookProcessInspection> InspectAsync(int processId, nint hwnd, CancellationToken ct)
        {
            CallCount++;
            var lease = new FakeLease();
            Leases.Add(lease);
            return Task.FromResult(new HookProcessInspection(Identity, lease));
        }
    }

    private sealed class FakeLease : IHookProcessLease
    {
        private static int _nextHandle = 3000;
        private int _hasExited;
        private int _disposeCount;
        public SafeProcessHandle Handle { get; } =
            new((nint)Interlocked.Increment(ref _nextHandle), ownsHandle: false);
        public bool HasExited
        {
            get => Volatile.Read(ref _hasExited) != 0;
            set => Volatile.Write(ref _hasExited, value ? 1 : 0);
        }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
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
        public int VirtualAllocCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public int FreeLibraryCalls { get; }
        public byte[]? WrittenBytes { get; private set; }
        public Action? AfterAllocate { get; set; }
        public Action? AfterWrite { get; set; }

        public nint VirtualAllocEx(nint process, nint address, nuint size, uint type, uint protect)
        {
            VirtualAllocCalls++;
            nint allocation = ++_nextHandle;
            AfterAllocate?.Invoke();
            return allocation;
        }

        public bool WriteProcessMemory(nint process, nint address, byte[] buffer, out nuint written)
        {
            WriteCalls++;
            WrittenBytes = buffer;
            written = WriteSucceeds ? (nuint)buffer.Length : 0;
            AfterWrite?.Invoke();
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
        private Mutex? _abandonedMutex;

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

        public static NativeControl CreateAbandoned(int pid, uint backendState)
        {
            var mapping = MemoryMappedFile.CreateNew($@"Local\ReTran.Hook.Control.V1.{pid}", 256,
                MemoryMappedFileAccess.ReadWrite, MemoryMappedFileOptions.None, HandleInheritability.None);
            var view = mapping.CreateViewAccessor(0, 256, MemoryMappedFileAccess.ReadWrite);
            var control = new NativeControl(mapping, view,
                new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\ReTran.Hook.ControlEvent.V1.{pid}"));
            control.WriteBytes(0, "RTHKCTL1"u8.ToArray());
            view.Write(8, 1u);
            view.Write(12, 256u);
            view.Write(16, (uint)pid);
            view.Write(20, 1u);
            view.Write(24, Hwnd.ToInt64());
            view.Write(32, 7UL);
            view.WriteArray(40, Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(), 0, 16);
            view.Write(56, 10u);
            view.Write(64, backendState);
            view.Write(88, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 10);

            control._abandonedMutex = new Mutex(false, $@"Local\ReTran.Hook.SessionMutex.V1.{pid}");
            using var acquired = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                control._abandonedMutex.WaitOne();
                acquired.Set();
            });
            thread.Start();
            Assert.True(acquired.Wait(TimeSpan.FromSeconds(2)));
            thread.Join(); // Exit without ReleaseMutex: the named mutex is now abandoned.
            return control;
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
        public void WriteU64(int offset, ulong value) => _view.Write(offset, value);

        public void SetBackendState(uint state)
        {
            _view.Write(64, state);
            _event.Set();
        }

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
            _abandonedMutex?.Dispose();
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
