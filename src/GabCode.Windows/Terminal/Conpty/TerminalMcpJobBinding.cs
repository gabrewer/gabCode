using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace GabCode.Windows.Terminal.Conpty;

internal sealed class TerminalMcpJobBinding
{
    internal const string Variable = "GABCODE_MCP_BINDING";
    private const string Prefix = "Local\\gabCode.mcp.";
    private const uint JobQuery = 0x0004;
    private const uint ProcessDuplicateHandle = 0x0040;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private readonly SafeKernelObjectHandle job;

    internal sealed record LaunchScope(string Workspace, string Worktree, string Git, string Session)
    {
        internal string JobName => Prefix + Session + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(Workspace).ToUpperInvariant() + "\0" + Path.GetFullPath(Worktree).ToUpperInvariant() + "\0" + Git.ToUpperInvariant())));
    }

    private sealed record LaunchDescriptor(LaunchScope Scope, int HostPid, long HostStarted, long JobHandle);

    internal TerminalMcpJobBinding(LaunchScope scope, SafeKernelObjectHandle job)
    {
        this.job = job;
        using var host = Process.GetCurrentProcess();
        Descriptor = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new LaunchDescriptor(
            scope, host.Id, host.StartTime.ToUniversalTime().ToFileTimeUtc(), job.DangerousGetHandle().ToInt64())));
    }

    internal string Descriptor { get; }
    internal bool IsLive => !job.IsClosed && !job.IsInvalid;

    internal bool IsProcessBound(int pid)
    {
        if (!IsLive) return false;
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        return !process.IsInvalid && IsProcessInJob(process, job, out var result) && result;
    }

    internal static bool VerifyDescriptor(string? descriptor, int callerPid) => Resolve(descriptor, callerPid) is not null;

    internal static LaunchScope? Resolve(string? descriptor, int callerPid)
    {
        if (string.IsNullOrEmpty(descriptor) || descriptor.Length > 30000 || callerPid <= 0) return null;
        try
        {
            var data = JsonSerializer.Deserialize<LaunchDescriptor>(Convert.FromBase64String(descriptor));
            if (data?.Scope is not { } scope || data.HostPid <= 0 || data.JobHandle <= 0 || !Guid.TryParseExact(scope.Session, "N", out _) ||
                !Path.IsPathFullyQualified(scope.Workspace) || !Path.IsPathFullyQualified(scope.Worktree) || scope.Git is null ||
                (scope.Git.Length != 0 && !Path.IsPathFullyQualified(scope.Git))) return null;
            using var host = OpenProcess(ProcessDuplicateHandle | ProcessQueryLimitedInformation | Synchronize, false, data.HostPid);
            using var caller = OpenProcess(ProcessQueryLimitedInformation, false, callerPid);
            if (host.IsInvalid || caller.IsInvalid || !GetProcessTimes(host, out var started, out _, out _, out _) || started != data.HostStarted)
                return null;
            var image = new StringBuilder(32768);
            var imageLength = (uint)image.Capacity;
            if (!QueryFullProcessImageNameW(host, 0, image, ref imageLength) ||
                !string.Equals(image.ToString(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return null;

            using var named = OpenJobObjectW(JobQuery, false, scope.JobName);
            if (named.IsInvalid || !IsProcessInJob(caller, named, out var member) || !member ||
                !DuplicateHandle(host, new IntPtr(data.JobHandle), GetCurrentProcess(), out var duplicate, JobQuery, false, 0)) return null;
            using (duplicate)
                return CompareObjectHandles(named, duplicate) && WaitForSingleObject(host, 0) == 258 ? scope : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or OverflowException or IOException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeKernelObjectHandle OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(SafeProcessHandle source, IntPtr sourceHandle, IntPtr target, out SafeKernelObjectHandle result, uint access, bool inherit, uint options);
    [DllImport("kernelbase.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CompareObjectHandles(SafeKernelObjectHandle first, SafeKernelObjectHandle second);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeKernelObjectHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder image, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
