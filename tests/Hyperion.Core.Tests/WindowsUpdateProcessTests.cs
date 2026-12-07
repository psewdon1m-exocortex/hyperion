using System.ComponentModel;
using System.Diagnostics;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsUpdateProcessTests
{
    [Fact]
    public void LimitedQueryResolvesRunningNativeImage()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process inventory"); return; }
        Assert.Equal(Environment.ProcessPath, WindowsUpdateTransaction.ReadProcessImagePath(Environment.ProcessId), ignoreCase: true);
    }

    [Fact]
    public void ExitedProcessCanLeaveTheInventory()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process inventory"); return; }
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/?");
        using var child = Process.Start(start)!;
        child.StandardOutput.ReadToEnd();
        child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(10_000));
        Assert.Null(WindowsUpdateTransaction.ReadProcessImagePath(child.Id));
    }

    [Fact]
    public void OfflineHealthRequiresTheExpectedExecutableVersion()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows executable metadata"); return; }
        var executable = Environment.ProcessPath!;
        var metadata = FileVersionInfo.GetVersionInfo(executable);
        var running = new Version(metadata.FileMajorPart, metadata.FileMinorPart, metadata.FileBuildPart);
        WindowsUpdateTransaction.RequireCandidateVersion(executable, running.ToString());

        var selectedRelease = new Version(running.Major, running.Minor, running.Build + 1);
        var failure = Assert.Throws<InvalidDataException>(() =>
            WindowsUpdateTransaction.RequireCandidateVersion(executable, selectedRelease.ToString()));
        Assert.Contains($"Expected {selectedRelease}.", failure.Message);
    }

    [Fact]
    public void InvalidProcessIdentityIsNotSilentlyIgnored()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process inventory"); return; }
        Assert.Throws<Win32Exception>(() => WindowsUpdateTransaction.ReadProcessImagePath(0));
    }
}
