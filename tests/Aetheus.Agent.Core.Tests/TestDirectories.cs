// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Tests;

/// <summary>Cleanup of the temporary directories the tests create.</summary>
internal static class TestDirectories
{
    /// <summary>Deletes <paramref name="path"/> with its content. A handle still open on it (a scanner, an
    /// antivirus) keeps the directory: the test outcome does not depend on it, so the leftover is reported as
    /// a diagnostic message of the test run instead of failing the test or being swallowed.</summary>
    internal static void Delete(string path)
    {
        if (!Directory.Exists(path))
            return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TestContext.Current.SendDiagnosticMessage($"Temporary directory {path} left behind: {ex.Message}");
        }
    }
}
