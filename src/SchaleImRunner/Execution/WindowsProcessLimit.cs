using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SchaleImRunner.Execution;

/// <summary>CLI-only process commit ceiling. Closing the handle neither kills the process nor removes its limit.</summary>
public sealed partial class WindowsProcessLimit : IDisposable
{
    public const int DefaultGiB = 24;
    public const int MaximumGiB = 24;
    private readonly SafeFileHandle job;

    private WindowsProcessLimit(SafeFileHandle job) => this.job = job;

    public static WindowsProcessLimit? InstallGiB(int gib = DefaultGiB)
    {
        if (gib is < 0 or > MaximumGiB)
            throw new ArgumentOutOfRangeException(nameof(gib), "Use 0 to disable, or 1..24 GiB.");
        return gib == 0 || !OperatingSystem.IsWindows()
            ? null
            : InstallBytes(gib * RunResources.GiB);
    }

    internal static WindowsProcessLimit InstallBytes(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Windows Job Objects are unavailable on this platform."
            );
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Cannot create the process memory-limit job.");
        }
        try
        {
            var limits = new ExtendedLimits
            {
                Basic = new() { Flags = 0x100 },
                ProcessMemory = checked((nuint)bytes),
            };
            if (
                !SetInformationJobObject(
                    handle,
                    9,
                    ref limits,
                    (uint)Marshal.SizeOf<ExtendedLimits>()
                )
            )
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Cannot configure the process memory-limit job."
                );
            using var process = Process.GetCurrentProcess();
            if (!AssignProcessToJobObject(handle, process.Handle))
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Cannot attach the process memory-limit job; the host may prohibit nested jobs."
                );
            return new(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => job.Dispose();

    internal long ReadLimitBytes()
    {
        if (
            !QueryInformationJobObject(
                job,
                9,
                out var limits,
                (uint)Marshal.SizeOf<ExtendedLimits>(),
                IntPtr.Zero
            )
        )
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "Cannot read the process memory-limit job."
            );
        if ((limits.Basic.Flags & 0x100) == 0)
            ThrowHelper.ThrowIfInvalidOperation("The process commit limit is not installed.");
        return checked((long)limits.ProcessMemory);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessUserTime,
            JobUserTime;
        public uint Flags;
        public nuint MinimumWorkingSet,
            MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass,
            SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations,
            WriteOperations,
            OtherOperations,
            ReadBytes,
            WriteBytes,
            OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemory,
            JobMemory,
            PeakProcessMemory,
            PeakJobMemory;
    }

    [LibraryImport(
        "kernel32.dll",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    private static partial SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        SafeFileHandle job,
        int kind,
        ref ExtendedLimits limits,
        uint length
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(
        SafeFileHandle job,
        int kind,
        out ExtendedLimits limits,
        uint length,
        IntPtr returnLength
    );
}
