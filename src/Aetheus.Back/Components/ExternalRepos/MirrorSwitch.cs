// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;

namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>
/// The disk half of a change of address: the new mirror is cloned into <see cref="StagedPath"/>, beside the former one, then
/// takes its final place by a rename, and leaves it the same way when the change cannot be stored. The former mirror is only
/// deleted by <see cref="RemoveFormer"/>, once the change is stored.
/// </summary>
internal sealed class MirrorSwitch
{
    // No slug starts with a dot: these names never meet a repository's.
    private const string Prefix = ".repoint-";

    private readonly string _formerPath;
    private readonly string _newPath;
    private readonly string _asidePath;
    private readonly ILogger _logger;
    private bool _applied;

    public MirrorSwitch(string formerPath, string newPath, ILogger logger)
    {
        (_formerPath, _newPath, _logger) = (formerPath, newPath, logger);
        // The project's own directory: the same volume, so that a rename is enough.
        var folder = Path.GetDirectoryName(newPath)!;
        StagedPath = Path.Combine(folder, $"{Prefix}new-{Guid.NewGuid():N}");
        _asidePath = Path.Combine(folder, $"{Prefix}old-{Guid.NewGuid():N}");
        // What a change interrupted by a stop of the backend left behind; the caller holds the project's mirror alone.
        if (Directory.Exists(folder))
            foreach (var leftover in Directory.GetDirectories(folder, $"{Prefix}*"))
                Remove(leftover);
    }

    public string StagedPath { get; }

    /// <summary>Puts the staged mirror in place; whatever stands there is kept aside.</summary>
    /// <exception cref="ConflictException">The directory is in use; everything is where it was.</exception>
    public void Apply()
    {
        try
        {
            if (Directory.Exists(_newPath)) Directory.Move(_newPath, _asidePath);
            Directory.Move(StagedPath, _newPath);
            _applied = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "[ExternalRepos] mirror {Mirror} could not be replaced", Name(_newPath));
            throw new ConflictException("The mirror of this repository is in use on the server and could not be replaced, nothing changed: try again.");
        }
    }

    /// <summary>Puts everything back where it was and drops the new clone. Never throws: the failure that led here is the one to report.</summary>
    public void Undo()
    {
        try
        {
            if (_applied) Directory.Move(_newPath, StagedPath);
            if (Directory.Exists(_asidePath)) Directory.Move(_asidePath, _newPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "[ExternalRepos] mirror {Mirror} could not be put back from {Aside}: its next refresh rebuilds it",
                Name(_newPath), Name(_asidePath));
        }
        Remove(StagedPath);
    }

    /// <summary>Deletes the former mirror; returns the name of the directory that could not be, null when none is left.</summary>
    public string? RemoveFormer()
    {
        var former = string.Equals(_formerPath, _newPath, StringComparison.OrdinalIgnoreCase) ? _asidePath : _formerPath;
        // The former name differs and a directory without a row stood at the new one: it goes too.
        if (former != _asidePath) Remove(_asidePath);
        return Remove(former) ? null : Name(former);
    }

    private bool Remove(string path)
    {
        try
        {
            RepositoryFolder.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "[ExternalRepos] directory {Mirror} could not be deleted; nothing reads it any more", Name(path));
            return false;
        }
    }

    private static string Name(string path) => RepositoryFolder.Name(path);
}
