using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ReTran.Core.Capture.Hook;

internal interface IHookProcessInspector
{
    Task<HookProcessInspection> InspectAsync(int processId, nint hwnd, CancellationToken ct);

    Task<HookProcessInspection> InspectForInjectionAsync(int processId, nint hwnd, CancellationToken ct) =>
        InspectAsync(processId, hwnd, ct);
}

internal interface IHookProcessLease : IDisposable
{
    SafeProcessHandle Handle { get; }
    bool HasExited { get; }
}

internal sealed class HookProcessInspection(
    HookProcessIdentity identity, IHookProcessLease processLease) : IDisposable
{
    private IHookProcessLease? _processLease = processLease;

    public HookProcessIdentity Identity { get; } = identity;
    public IHookProcessLease ProcessLease =>
        _processLease ?? throw new ObjectDisposedException(nameof(HookProcessInspection));

    public IHookProcessLease TakeProcessLease()
    {
        IHookProcessLease lease = ProcessLease;
        _processLease = null;
        return lease;
    }

    public void Dispose() => Interlocked.Exchange(ref _processLease, null)?.Dispose();
}

/// <summary>
/// Resolves live Win32 process identity and holds a process handle against PID reuse.
/// Resolve identity process Win32 đang sống và giữ process handle để chống PID reuse.
/// </summary>
public sealed class HookProcessInspector : IHookProcessInspector
{
    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private const ushort ImageFileMachineUnknown = 0;
    private const ushort ImageFileMachineAmd64 = 0x8664;

    /// <summary>
    /// Inspects a process and window without creating mappings or injecting code.
    /// Kiểm tra process và cửa sổ mà không tạo mapping hoặc inject code.
    /// </summary>
    /// <param name="processId">Expected positive PID, or zero to resolve it from the HWND. PID dương mong đợi, hoặc zero để resolve từ HWND.</param>
    /// <param name="hwnd">Nonzero window handle. HWND khác không.</param>
    /// <param name="ct">Token used to cancel executable hashing. Token để hủy hash executable.</param>
    /// <returns>The current process identity; its temporary process handle is released before return. Identity process hiện tại; process handle tạm được giải phóng trước khi trả về.</returns>
    /// <exception cref="HookCaptureException">Thrown when inspection, architecture, access, or identity validation fails. Ném khi inspection, architecture, quyền truy cập hoặc identity validation thất bại.</exception>
    public async Task<HookProcessIdentity> InspectAsync(
        int processId, nint hwnd, CancellationToken ct)
    {
        using HookProcessInspection inspection = await InspectOwnedAsync(processId, hwnd, ct, forInjection: false).ConfigureAwait(false);
        return inspection.Identity;
    }

    Task<HookProcessInspection> IHookProcessInspector.InspectAsync(
        int processId, nint hwnd, CancellationToken ct) =>
        InspectOwnedAsync(processId, hwnd, ct, forInjection: false);

    Task<HookProcessInspection> IHookProcessInspector.InspectForInjectionAsync(
        int processId, nint hwnd, CancellationToken ct) =>
        InspectOwnedAsync(processId, hwnd, ct, forInjection: true);

    private static async Task<HookProcessInspection> InspectOwnedAsync(
        int processId, nint hwnd, CancellationToken ct, bool forInjection)
    {
        if (processId < 0 || hwnd == 0)
            throw Denied("PID must be nonnegative and HWND must be nonzero.");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw Denied("hook capture requires an x64 Core process.");

        uint windowPid = GetWindowProcessId(hwnd);
        if (windowPid == 0 || windowPid > int.MaxValue || (processId != 0 && processId != (int)windowPid))
            throw Denied("window is dead or does not belong to the requested process.");

        uint access = ProcessQueryLimitedInformation | Synchronize;
        if (forInjection)
        {
            access |= ProcessCreateThread | ProcessVmOperation | ProcessVmWrite | ProcessVmRead;
        }
        nint rawHandle = OpenProcess(access, false, windowPid);
        if (rawHandle == 0)
            throw Denied($"cannot open process: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        var lease = new Win32HookProcessLease(new SafeProcessHandle(rawHandle, ownsHandle: true));
        try
        {
            if (lease.HasExited) throw Denied("process has exited.");
            ValidateArchitecture(lease.Handle);
            string path = QueryExecutablePath(lease.Handle);
            ct.ThrowIfCancellationRequested();

            byte[] hash;
            try
            {
                await using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Denied($"cannot hash executable: {ex.Message}", ex);
            }

            if (lease.HasExited || GetWindowProcessId(hwnd) != windowPid)
                throw Denied("process exited or HWND ownership changed during inspection.");

            var identity = new HookProcessIdentity(
                checked((int)windowPid), hwnd, Path.GetFullPath(path),
                Convert.ToHexString(hash).ToLowerInvariant(), Path.GetFileName(path));
            return new HookProcessInspection(identity, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static uint GetWindowProcessId(nint hwnd)
    {
        if (!IsWindow(hwnd)) return 0;
        GetWindowThreadProcessId(hwnd, out uint processId);
        return processId;
    }

    private static void ValidateArchitecture(SafeProcessHandle process)
    {
        if (!IsWow64Process2(process, out ushort processMachine, out ushort nativeMachine))
            throw Denied($"cannot inspect process architecture: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        ushort effectiveMachine = processMachine == ImageFileMachineUnknown ? nativeMachine : processMachine;
        if (effectiveMachine != ImageFileMachineAmd64)
            throw Denied("only x64 target processes are supported.");
    }

    private static string QueryExecutablePath(SafeProcessHandle process)
    {
        var buffer = new StringBuilder(32_768);
        int length = buffer.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, buffer, ref length))
            throw Denied($"cannot query executable path: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        if (length <= 0) throw Denied("process returned an empty executable path.");
        return buffer.ToString(0, length);
    }

    private static HookCaptureException Denied(string message, Exception? inner = null) =>
        new("consent-denied", message, inner);

    private sealed class Win32HookProcessLease(SafeProcessHandle handle) : IHookProcessLease
    {
        public SafeProcessHandle Handle { get; } = handle;

        public bool HasExited
        {
            get
            {
                if (Handle.IsClosed || Handle.IsInvalid) return true;
                return WaitForSingleObject(Handle, 0) switch
                {
                    WaitObject0 => true,
                    WaitTimeout => false,
                    _ => true, // Failure or an unknown result must fail closed.
                };
            }
        }

        public void Dispose() => Handle.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(
        SafeProcessHandle hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
}
