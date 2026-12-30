// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Git;

/// <summary>The folder of a repository on the server's disk, hosted or mirror.</summary>
internal static class RepositoryFolder
{
    /// <summary>Deletes a folder; false when there was none.</summary>
    public static bool Delete(string path)
    {
        if (!Directory.Exists(path)) return false;
        GitProcessRunner.ClearReadOnlyAttributes(path);
        Directory.Delete(path, recursive: true);
        return true;
    }

    /// <summary>Deletes the folder of a repository whose rows are gone. The removal is stored by then: a folder that cannot be
    /// deleted (a file in use) is logged and returned by its name, never turned into a failure. Null when none is left.</summary>
    public static string? DeleteOrName(string path, ILogger logger)
    {
        try
        {
            Delete(path);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Repository folder {Folder} could not be deleted; nothing reads it any more", Name(path));
            return Name(path);
        }
    }

    /// <summary>What the caller of a removal is told of the folder that stays.</summary>
    public static string Warning(string name) =>
        $"The folder {name} could not be deleted from the server's disk. Nothing reads it any more; no repository of that name can be created while it is there.";

    /// <summary>The project and the folder, without the server's own path.</summary>
    public static string Name(string path) => $"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}";
}
