using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SchaleImRunner.Execution;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Stress")]
public partial class WindowsProcessLimitTests
{
    private const string ProbeMode = "SCHALE_PROCESS_MEMORY_PROBE";

    [Test]
    public async Task DisabledAndInvalidLimitsDoNotInstallAJob()
    {
        await Assert.That(WindowsProcessLimit.InstallGiB(0)).IsNull();
        await Assert
            .That(() => WindowsProcessLimit.InstallGiB(-1))
            .Throws<ArgumentOutOfRangeException>();
        await Assert
            .That(() => WindowsProcessLimit.InstallGiB(25))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task NativeLimitIsEnforcedInASeparateProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(WindowsProcessLimit.InstallGiB()).IsNull();
            return;
        }
        if (Environment.GetEnvironmentVariable(ProbeMode) is { } mode)
        {
            if (mode == "enforce")
            {
                using var current = Process.GetCurrentProcess();
                long limitBytes = current.PrivateMemorySize64 + (128L << 20);
                using var limit = WindowsProcessLimit.InstallBytes(limitBytes);
                await Assert.That(limit.ReadLimitBytes()).IsEqualTo(limitBytes);
                nint small = VirtualAlloc(0, 1u << 20, 0x3000, 4);
                try
                {
                    await Assert.That(small != 0).IsTrue();
                }
                finally
                {
                    if (small != 0)
                        VirtualFree(small, 0, 0x8000);
                }
                nint tooLarge = VirtualAlloc(0, 256u << 20, 0x3000, 4);
                try
                {
                    await Assert.That(tooLarge == 0).IsTrue();
                }
                finally
                {
                    if (tooLarge != 0)
                        VirtualFree(tooLarge, 0, 0x8000);
                }
                return;
            }
            int gib = int.Parse(mode, CultureInfo.InvariantCulture);
            using var configured =
                gib == 16 ? WindowsProcessLimit.InstallGiB() : WindowsProcessLimit.InstallGiB(gib);
            if (gib == 0)
                await Assert.That(configured).IsNull();
            else
                await Assert.That(configured!.ReadLimitBytes()).IsEqualTo(gib * RunResources.GiB);
            return;
        }

        // Job association lasts until process exit; keep limits off the shared test runner.
        foreach (string childMode in new[] { "0", "16", "24", "enforce" })
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(typeof(WindowsProcessLimitTests).Assembly.Location);
            start.ArgumentList.Add("--treenode-filter");
            start.ArgumentList.Add(
                "/*/*/WindowsProcessLimitTests/NativeLimitIsEnforcedInASeparateProcess"
            );
            start.Environment[ProbeMode] = childMode;
            using var child =
                Process.Start(start)
                ?? throw new InvalidOperationException("Could not start memory-limit probe.");
            Task<string> stdout = child.StandardOutput.ReadToEndAsync();
            Task<string> stderr = child.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await child.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
            }
            string output = await stdout + await stderr;
            if (child.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Memory-limit probe {childMode} failed: {output}"
                );
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint VirtualAlloc(
        nint address,
        nuint size,
        uint allocationType,
        uint protect
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(nint address, nuint size, uint freeType);
}
