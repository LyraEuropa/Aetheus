// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

/// <summary>PLAN-003 L51: the bash behind the <c>shell.posix</c> capability. Linux has <c>/bin/bash</c>; Windows has Git
/// for Windows' <c>bin\bash.exe</c>, found in Program Files or beside the <c>git.exe</c> of PATH, and never the WSL
/// launcher <c>System32\bash.exe</c>, which the PATH of the production Windows agent (DESKTOP-G3DN2PK) resolves first for
/// a bare <c>bash</c>.</summary>
public sealed class PosixShellLocatorTests
{
    [Fact]
    public void OnLinux_TheBashIsBinBash_WhenItExists()
    {
        Assert.Equal("/bin/bash", PosixShellLocator.Find(windows: false, path => path == "/bin/bash", _ => null));
        Assert.Null(PosixShellLocator.Find(windows: false, _ => false, _ => null));
    }

    [Fact]
    public void OnWindows_GitForWindowsInProgramFiles_IsFound()
    {
        var bash = Path.Combine(@"C:\Program Files", "Git", "bin", "bash.exe");

        var found = PosixShellLocator.Find(
            windows: true, path => path == bash, name => name == "ProgramFiles" ? @"C:\Program Files" : null);

        Assert.Equal(bash, found);
    }

    [PlatformFact("windows")]
    public void OnWindows_TheWslLauncherOnPath_IsNeverTaken_ButAGitElsewhereOnPathIs()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Windows\system32\bash.exe",
            @"C:\Users\agent\AppData\Local\Microsoft\WindowsApps\bash.exe",
            @"D:\Tools\Git\cmd\git.exe",
            @"D:\Tools\Git\bin\bash.exe"
        };
        string? Variable(string name) => name == "PATH"
            ? @"C:\Windows\system32;C:\Users\agent\AppData\Local\Microsoft\WindowsApps;D:\Tools\Git\cmd"
            : null;

        Assert.Equal(@"D:\Tools\Git\bin\bash.exe", PosixShellLocator.Find(windows: true, files.Contains, Variable));
        files.Remove(@"D:\Tools\Git\cmd\git.exe");
        Assert.Null(PosixShellLocator.Find(windows: true, files.Contains, Variable));
    }
}
