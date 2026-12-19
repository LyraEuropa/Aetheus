// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using Aetheus.Back.Components.Git;
using Microsoft.Extensions.Logging;

namespace Aetheus.Back.Tests;

/// <summary>
/// O-39d: the git child processes of the backend (ls-remote, smart HTTP, streamed blobs and archives) were killed
/// with <c>Process.Kill(entireProcessTree: true)</c> inside catches that let a refusal (AggregateException,
/// Win32Exception) escape: thrown from GitSmartHttpService's catch, it replaced the request's real failure.
/// The refusal paths are proved through the kill primitive, without a process the test may not signal.
/// </summary>
public sealed class GitProcessTerminationTests
{
    [Fact]
    public void ATreeKillRefused_FallsBackToTheRootProcess_AndWarns()
    {
        var calls = new List<bool>();
        var logger = new RecordingLogger<GitProcessTerminationTests>();

        var killed = GitProcessTermination.Kill(
            entireTree =>
            {
                calls.Add(entireTree);
                if (entireTree)
                    throw new AggregateException(new Win32Exception(1, "Operation not permitted"));
            },
            processId: 4242,
            logger);

        Assert.True(killed);
        Assert.Equal([true, false], calls);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("4242", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(Win32Exception))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(NotSupportedException))]
    public void ARootKillRefusedToo_IsLoggedAsAnError_NeverThrown(Type refusal)
    {
        var logger = new RecordingLogger<GitProcessTerminationTests>();

        var killed = GitProcessTermination.Kill(
            _ => throw (Exception)Activator.CreateInstance(refusal)!,
            processId: 4243,
            logger);

        Assert.True(killed);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains("4243", StringComparison.Ordinal));
    }

    [Fact]
    public void AProcessThatAlreadyExited_IsTheExpectedRace_LoggedAtDebugOnly()
    {
        var calls = new List<bool>();
        var logger = new RecordingLogger<GitProcessTerminationTests>();

        var killed = GitProcessTermination.Kill(
            entireTree =>
            {
                calls.Add(entireTree);
                throw new InvalidOperationException("No process is associated with this object.");
            },
            processId: 4244,
            logger);

        Assert.False(killed);
        Assert.Equal([true], calls);
        Assert.All(logger.Entries, entry => Assert.Equal(LogLevel.Debug, entry.Level));
    }

    [Fact]
    public void AnUnexpectedException_IsNeverSwallowed()
    {
        var logger = new RecordingLogger<GitProcessTerminationTests>();

        Assert.Throws<OutOfMemoryException>(() => GitProcessTermination.Kill(
            _ => throw new OutOfMemoryException(), processId: 4245, logger));
    }
}
