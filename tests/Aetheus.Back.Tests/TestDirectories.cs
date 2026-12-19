// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Tests;

/// <summary>Cleanup of the temporary directories the tests create.</summary>
internal static class TestDirectories
{
    /// <summary>Deletes <paramref name="path"/> with its content, after clearing the read-only attribute git
    /// puts on its pack and object files on Windows. A handle still open on it (a git process, a scanner, an
    /// antivirus) keeps the directory: the test outcome does not depend on it, so the leftover is reported as
    /// a diagnostic message of the test run instead of failing the test or being swallowed.</summary>
    internal static void Delete(string path)
    {
        if (!Directory.Exists(path))
            return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TestContext.Current.SendDiagnosticMessage($"Temporary directory {path} left behind: {ex.Message}");
        }
    }
}
