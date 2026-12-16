using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ReTran.Core.Capture.Hook;

internal interface IHookInjectionApi
{
    int LastError { get; }
    nint OpenProcess(uint access, bool inherit, uint processId);
    nint VirtualAllocEx(nint process, nint address, nuint size, uint type, uint protect);
    bool WriteProcessMemory(nint process, nint address, byte[] buffer, out nuint written);
    nint CreateRemoteThread(nint process, nint startAddress, nint parameter, out uint threadId);
    uint WaitForSingleObject(nint handle, uint milliseconds);
    bool GetExitCodeThread(nint thread, out uint exitCode);
    bool VirtualFreeEx(nint process, nint address);
    bool CloseHandle(nint handle);
    nint GetModuleHandleW(string moduleName);
    nint GetProcAddress(nint module, string procName);
}

internal sealed class ProcessInjector : IHookInjector
{
    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x0010_0000;
    private const uint MemCommitReserve = 0x3000;
    private const uint PageReadWrite = 0x04;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;

    private readonly IHookInjectionApi _api;
    private readonly string _dllPath;
    private readonly TimeSpan _timeout;

    internal ProcessInjector()
        : this(new Win32HookInjectionApi(), AppContext.BaseDirectory, TimeSpan.FromSeconds(10))
    {
    }

    internal ProcessInjector(IHookInjectionApi api, string coreBaseDirectory, TimeSpan timeout)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        ArgumentException.ThrowIfNullOrWhiteSpace(coreBaseDirectory);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _dllPath = Path.GetFullPath(Path.Combine(coreBaseDirectory, "native", "retran_hook.dll"));
        _timeout = timeout;
    }

    public void Inject(HookPermitBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!File.Exists(_dllPath)) throw Failed($"packaged hook DLL is missing: {_dllPath}");

        byte[] pathBytes = Encoding.Unicode.GetBytes(_dllPath + "\0");
        nint process = 0;
        nint remotePath = 0;
        nint thread = 0;
        bool preserveRemotePath = false;
        try
        {
            uint access = ProcessCreateThread | ProcessVmOperation | ProcessVmWrite | ProcessVmRead
                | ProcessQueryLimitedInformation | Synchronize;
            process = _api.OpenProcess(access, false, (uint)binding.Permit.ProcessId);
            if (process == 0) throw FailedLast("OpenProcess");

            nint kernel = _api.GetModuleHandleW("kernel32.dll");
            nint loadLibrary = kernel == 0 ? 0 : _api.GetProcAddress(kernel, "LoadLibraryW");
            if (loadLibrary == 0) throw FailedLast("LoadLibraryW address resolution");

            remotePath = _api.VirtualAllocEx(process, 0, (nuint)pathBytes.Length, MemCommitReserve, PageReadWrite);
            if (remotePath == 0) throw FailedLast("VirtualAllocEx");
            if (!_api.WriteProcessMemory(process, remotePath, pathBytes, out nuint written)
                || written != (nuint)pathBytes.Length)
                throw FailedLast("WriteProcessMemory");

            // OpenProcess/allocation/write can also block. No remote thread is created until the
            // same bound permit and current identity pass one final check at this exact boundary.
            binding.ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (binding.IsReleased || binding.Permit.Revoked || !binding.Permit.Bound)
                throw new HookCaptureException("consent-denied", "the bound permit changed before remote thread creation.");
            thread = _api.CreateRemoteThread(process, loadLibrary, remotePath, out _);
            if (thread == 0) throw FailedLast("CreateRemoteThread");

            uint milliseconds = checked((uint)Math.Clamp((int)_timeout.TotalMilliseconds, 1, int.MaxValue));
            uint wait = _api.WaitForSingleObject(thread, milliseconds);
            if (wait != WaitObject0)
            {
                // The remote thread may still read its argument. Keep that page alive until target
                // process exit, but disable bootstrap before closing handles so a late load is dormant.
                preserveRemotePath = true;
                HookSharedMemory.Disable(binding.Permit.ProcessId);
                string detail = wait == WaitTimeout ? "timed out" : $"wait failed ({wait})";
                throw Failed($"remote LoadLibraryW {detail}.");
            }
            if (!_api.GetExitCodeThread(thread, out uint exitCode)) throw FailedLast("GetExitCodeThread");
            if (exitCode == 0) throw Failed("remote LoadLibraryW returned failure.");
        }
        finally
        {
            if (thread != 0) _api.CloseHandle(thread);
            if (remotePath != 0 && !preserveRemotePath) _api.VirtualFreeEx(process, remotePath);
            if (process != 0) _api.CloseHandle(process);
        }
    }

    private static HookCaptureException Failed(string message) => new("injection-failed", message);

    private HookCaptureException FailedLast(string operation) =>
        Failed($"{operation} failed: {new Win32Exception(_api.LastError).Message}");
}

internal sealed class Win32HookInjectionApi : IHookInjectionApi
{
    public int LastError => Marshal.GetLastWin32Error();

    public nint OpenProcess(uint access, bool inherit, uint processId) => OpenProcessNative(access, inherit, processId);

    public nint VirtualAllocEx(nint process, nint address, nuint size, uint type, uint protect) =>
        VirtualAllocExNative(process, address, size, type, protect);

    public bool WriteProcessMemory(nint process, nint address, byte[] buffer, out nuint written) =>
        WriteProcessMemoryNative(process, address, buffer, (nuint)buffer.Length, out written);

    public nint CreateRemoteThread(nint process, nint startAddress, nint parameter, out uint threadId) =>
        CreateRemoteThreadNative(process, 0, 0, startAddress, parameter, 0, out threadId);

    public uint WaitForSingleObject(nint handle, uint milliseconds) => WaitForSingleObjectNative(handle, milliseconds);

    public bool GetExitCodeThread(nint thread, out uint exitCode) => GetExitCodeThreadNative(thread, out exitCode);

    public bool VirtualFreeEx(nint process, nint address) => VirtualFreeExNative(process, address, 0, 0x8000);

    public bool CloseHandle(nint handle) => CloseHandleNative(handle);

    public nint GetModuleHandleW(string moduleName) => GetModuleHandleWNative(moduleName);

    public nint GetProcAddress(nint module, string procName) => GetProcAddressNative(module, procName);

    [DllImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static extern nint OpenProcessNative(
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "VirtualAllocEx", SetLastError = true)]
    private static extern nint VirtualAllocExNative(
        nint process, nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", EntryPoint = "WriteProcessMemory", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemoryNative(
        nint process, nint baseAddress, [In] byte[] buffer, nuint size, out nuint written);

    [DllImport("kernel32.dll", EntryPoint = "CreateRemoteThread", SetLastError = true)]
    private static extern nint CreateRemoteThreadNative(
        nint process, nint threadAttributes, nuint stackSize, nint startAddress,
        nint parameter, uint creationFlags, out uint threadId);

    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    private static extern uint WaitForSingleObjectNative(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", EntryPoint = "GetExitCodeThread", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeThreadNative(nint thread, out uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "VirtualFreeEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeExNative(nint process, nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandleNative(nint handle);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleWNative(string moduleName);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddressNative(nint module, string procName);
}
