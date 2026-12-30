// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Collectors;

/// <summary>
/// The source of a bind mount, in one form whatever the way it was written. Docker on Linux cleans the path before it
/// stores it, Docker Desktop keeps it as typed: <c>/tmp/..</c>, <c>//var/run/docker.sock</c> or <c>C:/Users/..</c> stay so in
/// its answer (read on Docker Desktop 29.10.1). A link of the host that leads elsewhere is not followed: the agent only
/// sees the text.
/// </summary>
internal static class DockerHostPath
{
    /// <summary>The folders under which the virtual machine of Docker Desktop holds each Windows drive by its letter. The
    /// empty one stands for <c>/c</c>, which Docker Desktop also takes for the drive.</summary>
    private static readonly string[] DriveFolders = ["", "/run/desktop/mnt/host", "/host_mnt", "/mnt/host"];

    /// <summary>Resolves <c>.</c>, <c>..</c>, repeated and trailing separators as text, as Docker does. A Windows path
    /// becomes <c>C:/folder</c> with its letter in upper case, and <c>/var/run</c> becomes the <c>/run</c> it links to. A
    /// text that is no absolute path is returned as it is.</summary>
    internal static string Normalize(string source)
    {
        var onDrive = StartsWithDrive(source);
        if (!onDrive && !source.StartsWith('/')) return source;
        var segments = new List<string>();
        // A backslash separates folders on a Windows drive only; elsewhere it is a character of the name.
        foreach (var segment in (onDrive ? source[2..].Replace('\\', '/') : source).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment != "..") segments.Add(segment);
            else if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
        }
        var path = "/" + string.Join('/', segments);
        if (onDrive) return char.ToUpperInvariant(source[0]) + ":" + path;
        return IsUnder(path, "/var/run") ? path["/var".Length..] : path;
    }

    /// <summary>Whether <paramref name="path"/>, normalized, is the whole disk: <c>/</c>, a Windows drive, or a folder of
    /// the virtual machine of Docker Desktop that holds them all. On a Linux server a folder named by a single letter at
    /// the root (<c>/c</c>) reads the same and is reported too.</summary>
    internal static bool IsWholeDisk(string path) =>
        path is "/" or "/run/desktop" or "/run/desktop/mnt"
        || (StartsWithDrive(path) && path.Length == 3)
        || Array.Exists(DriveFolders, folder => folder.Length > 0 && path == folder)
        || Array.Exists(DriveFolders, folder => IsDriveOf(path, folder));

    /// <summary>Whether <paramref name="path"/>, normalized, is <paramref name="directory"/> or inside it.</summary>
    internal static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory, StringComparison.Ordinal)
        && (path.Length == directory.Length || path[directory.Length] == '/');

    private static bool IsDriveOf(string path, string folder) =>
        path.Length == folder.Length + 2 && IsUnder(path, folder) && char.IsAsciiLetter(path[^1]);

    private static bool StartsWithDrive(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] is '/' or '\\');
}
