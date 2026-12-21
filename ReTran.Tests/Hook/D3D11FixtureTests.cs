using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using Xunit;

namespace RetranCore.Tests.Hook;

public sealed class D3D11FixtureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory(Explicit = true)]
    [InlineData("present")]
    [InlineData("present1")]
    public async Task WindowedRepositoryFixture_ExactPixelsAndStrictSequences(string presentApi)
    {
        string root = FindRepositoryRoot();
        string fixture = Path.Combine(root, "ReTran.OCR", "hook", "target", "release", "d3d11_fixture.exe");
        string stagedDll = Path.Combine(root, "ReTran.Core", "native", "retran_hook.dll");
        Assert.True(File.Exists(fixture), $"Build the repository fixture first: {fixture}");
        Assert.True(File.Exists(stagedDll), $"Run Tools/Hook/BuildHook.ps1 first: {stagedDll}");

        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "native", "retran_hook.dll")),
            "The ordinary Core project build must copy the optional staged DLL to output.");

        string reportPath = Path.Combine(Path.GetTempPath(), "opencode", "retran-hook",
            $"managed-{presentApi}-{Guid.NewGuid():N}.json");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fixture,
                Arguments = $"--mode windowed --present {presentApi} --frames 0 --width 64 --height 48 --report \"{reportPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        HookSessionManager? manager = null;
        ICaptureSource? source = null;
        try
        {
            Assert.True(process.Start());
            string readyLine = await process.StandardOutput.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct)
                ?? throw new InvalidDataException("Fixture exited before FIXTURE_READY.");
            Assert.StartsWith("FIXTURE_READY ", readyLine, StringComparison.Ordinal);
            using JsonDocument ready = JsonDocument.Parse(readyLine["FIXTURE_READY ".Length..]);
            int pid = ready.RootElement.GetProperty("pid").GetInt32();
            Assert.Equal(process.Id, pid);
            nint hwnd = checked((nint)Convert.ToInt64(ready.RootElement.GetProperty("hwnd").GetString(), 16));
            Assert.Equal("windowed", ready.RootElement.GetProperty("mode").GetString());
            string expectedPresentApi = presentApi == "present" ? "Present" : "Present1";
            Assert.Equal(expectedPresentApi, ready.RootElement.GetProperty("present_api").GetString());
            Assert.True(ready.RootElement.GetProperty("swapchain_preexisting").GetBoolean());

            manager = new HookSessionManager();
            JsonNode authorized = (await manager.AuthorizeAsync(new JsonObject
            {
                ["processId"] = pid,
                ["hwnd"] = ready.RootElement.GetProperty("hwnd").GetString(),
            }, Ct))!;
            Guid permit = Guid.Parse(authorized["permit"]!.GetValue<string>());
            source = await manager.PrepareSourceAsync(new HookTarget(pid, hwnd), permit, 10, Ct);

            var samples = new ConcurrentQueue<Sample>();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? failure = null;
            ((ICaptureFailureSource)source).Failed += (_, e) =>
            {
                failure = e.Reason + ": " + e.Message;
                failed.TrySetResult(failure);
            };
            source.FrameArrived += (_, e) =>
            {
                using (e.Frame)
                    samples.Enqueue(new Sample(e.Frame.Width, e.Frame.Height, e.Frame.Pixels.ToArray()));
                if (samples.Count >= 3) completed.TrySetResult();
            };

            source.Start();
            try
            {
                Task outcome = await Task.WhenAny(completed.Task, failed.Task).WaitAsync(TimeSpan.FromSeconds(20), Ct);
                if (outcome == failed.Task)
                    throw new InvalidDataException($"Live fixture capture failed: {failure}; {ControlDiagnostics(pid)}");
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"No fixture frames. failure={failure ?? "none"}; {ControlDiagnostics(pid)}", ex);
            }
            source.Stop();
            Assert.Null(failure);

            Sample[] captured = samples.ToArray();
            Assert.True(captured.Length >= 3, $"Expected at least three frames, got {captured.Length}.");
            ulong previous = 0;
            foreach (Sample sample in captured)
            {
                Assert.Equal(64, sample.Width);
                Assert.Equal(48, sample.Height);
                Assert.Equal(64 * 48 * 4, sample.Pixels.Length);
                ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(sample.Pixels.AsSpan(0, 8));
                Assert.True(sequence > previous, $"Fixture sequence {sequence} did not increase after {previous}.");
                previous = sequence;
                byte[] expectedBgra = [unchecked((byte)(sequence * 37)), unchecked((byte)(sequence * 67)),
                    unchecked((byte)(sequence * 97)), 255];
                for (int pixel = 2; pixel < 64 * 48; pixel++)
                    Assert.Equal(expectedBgra, sample.Pixels.AsSpan(pixel * 4, 4).ToArray());
            }
        }
        finally
        {
            if (source is not null)
            {
                source.Stop();
                source.Dispose();
            }
            manager?.Dispose();
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(5_000)) process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync(Ct);
        }

        Assert.Equal(0, process.ExitCode);
        using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath, Ct));
        Assert.Equal("ok", report.RootElement.GetProperty("status").GetString());
        Assert.Equal("windowed", report.RootElement.GetProperty("mode").GetString());
        Assert.Equal(presentApi == "present" ? "Present" : "Present1",
            report.RootElement.GetProperty("present_api").GetString());
        Assert.True(report.RootElement.GetProperty("self_check").GetProperty("exact_bgra_match").GetBoolean());
    }

    [Fact]
    public void DisposeTwice_IsSafe()
    {
        const int pid = 1_800_000_001;
        var memory = new HookSharedMemory(new HookTarget(pid, 0x10A3C));
        using var mapping = MemoryMappedFile.OpenExisting(
            $@"Local\ReTran.Hook.Control.V1.{pid}", MemoryMappedFileRights.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, 256, MemoryMappedFileAccess.ReadWrite);
        view.Write(64, 4u);

        memory.Dispose();
        memory.Dispose();

        Assert.Equal(2u, view.ReadUInt32(20));
    }

    private static string ControlDiagnostics(int pid)
    {
        try
        {
            using var mapping = MemoryMappedFile.OpenExisting($@"Local\ReTran.Hook.Control.V1.{pid}", MemoryMappedFileRights.ReadWrite);
            using var view = mapping.CreateViewAccessor(0, 256, MemoryMappedFileAccess.Read);
            return $"requested={view.ReadUInt32(20)}, api={view.ReadUInt32(60)}, state={view.ReadUInt32(64)}, " +
                $"terminal={view.ReadUInt32(68)}, required={view.ReadUInt32(72)}x{view.ReadUInt32(76)}, " +
                $"frameGen={view.ReadUInt64(80)}, ready={view.ReadUInt32(108)}, latest={view.ReadUInt64(112)}, " +
                $"detours={view.ReadUInt64(128)}, readbacks={view.ReadUInt64(136)}, " +
                $"coreHeartbeat={view.ReadInt64(88)}, hookHeartbeat={view.ReadInt64(96)}, " +
                $"hresult=0x{view.ReadInt32(104):X8}";
        }
        catch (Exception ex)
        {
            return $"control unavailable: {ex.Message}";
        }
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "ReTran.OCR", "hook", "Cargo.toml")))
                return current.FullName;
        throw new DirectoryNotFoundException("Could not locate the ReTran repository root.");
    }

    private sealed record Sample(int Width, int Height, byte[] Pixels);
}
