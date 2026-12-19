// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

public sealed class SourceComplexityLoadTests
{
    [Fact]
    public void GdscriptLoad_ReadsTheProjectRelativeToProjectGodot_AndCountsVendoredAddonsApart()
    {
        using var workspace = new Workspace();
        Write(workspace.Path, "game/project.godot", "config_version=5\n");
        Write(workspace.Path, "game/scripts/player.gd", "extends Node\n");
        Write(workspace.Path, "game/addons/plugin/plugin.gd", "extends EditorPlugin\n");
        Write(workspace.Path, "game/.godot/editor/cache.gd", "extends Node\n");
        Write(workspace.Path, ".claude/skills/copy.gd", "extends Node\n");

        var load = SourceComplexityPublisher.Load(workspace.Path, IndentedLanguage.GdScript);

        Assert.Null(load.Error);
        var file = Assert.Single(load.Files);
        Assert.Equal("scripts/player.gd", file.RelativePath);
        Assert.Equal(Path.GetFullPath(Path.Combine(workspace.Path, "game")), file.ProjectRoot);
        Assert.Equal(1, load.Vendored);
    }

    [Fact]
    public void PythonLoad_KeepsAnAddonsFolderOutsideAGodotProject()
    {
        using var workspace = new Workspace();
        Write(workspace.Path, "tools/addons/build.py", "print(1)\n");
        Write(workspace.Path, "tools/__pycache__/build.py", "print(1)\n");

        var load = SourceComplexityPublisher.Load(workspace.Path, IndentedLanguage.Python);

        Assert.Equal(["tools/addons/build.py"], load.Files.Select(file => file.RelativePath));
        Assert.Equal(0, load.Vendored);
    }

    private sealed class Workspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("aetheus-source-load-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private static void Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
