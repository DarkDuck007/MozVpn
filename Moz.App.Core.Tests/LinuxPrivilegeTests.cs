using Moz.App.Core.Services.Vpn;
using Moz.App.Core.ViewModels;

namespace Moz.App.Core.Tests;

/// <summary>A tunnel that cannot get root must say why, in words the user can act on.</summary>
public sealed class LinuxPrivilegeTests
{
    [Fact]
    public void Missing_pkexec_names_the_program_and_how_to_install_it()
    {
        var (what, hint) = MainViewModel.DescribeTunFailure(LinuxPrivilegeHelper.PkexecMissing());
        Assert.Contains("pkexec", what);
        Assert.Contains("not installed", what);
        Assert.Contains("sudo apt install pkexec", hint);
    }

    // Messages as printed by pkexec 126.
    [Theory]
    [InlineData(126, "Error executing command as another user: Request dismissed", "cancelled")]
    [InlineData(127, "Error executing command as another user: Not authorized\n\nThis incident has been reported.", "did not grant")]
    [InlineData(127, "Error executing command as another user: No authentication agent found.", "agent")]
    [InlineData(127, "Error creating textual authentication agent: Error opening current controlling terminal for the process (`/dev/tty'): No such device or address", "agent")]
    [InlineData(127, "Error getting authority: Error initializing authority: Could not connect: No such file or directory", "not answering")]
    public void Pkexec_refusals_are_explained(int code, string output, string expected)
    {
        var failure = LinuxPrivilegeHelper.ExplainPkexecFailure(code, output);
        Assert.NotNull(failure);
        Assert.Contains(expected, failure.WhatHappened);
        Assert.Contains(output.Split('\n')[0], failure.Message);
    }

    [Theory]
    [InlineData(1, "FATAL[0000] start service: configure tun interface: operation not permitted")]
    [InlineData(127, "moz-tun-run.sh: 1: sing-box: not found")]
    public void Failures_of_the_helper_itself_are_not_blamed_on_pkexec(int code, string output) =>
        Assert.Null(LinuxPrivilegeHelper.ExplainPkexecFailure(code, output));

    [Fact]
    public void Finds_only_executable_files_in_absolute_directories()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("moz-pkexec-").FullName;
        try
        {
            var plain = Directory.CreateDirectory(Path.Combine(root, "plain")).FullName;
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            File.WriteAllText(Path.Combine(plain, "pkexec"), "");
            File.WriteAllText(Path.Combine(real, "pkexec"), "");
            File.SetUnixFileMode(Path.Combine(plain, "pkexec"), UnixFileMode.UserRead);
            File.SetUnixFileMode(Path.Combine(real, "pkexec"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            Assert.Null(LinuxPrivilegeHelper.FindExecutable("pkexec", [".", plain]));
            Assert.Equal(Path.Combine(real, "pkexec"), LinuxPrivilegeHelper.FindExecutable("pkexec", [".", plain, real]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
