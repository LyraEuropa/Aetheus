// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Functions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>D22-WLANG: a tool started by a pipeline function answers in English, read as UTF-8, unless the run's own
/// variables ask for another language.</summary>
public sealed class FunctionShellTests
{
    [Fact]
    public void ATool_SpeaksEnglish_AndItsOutputIsReadAsUtf8()
    {
        var startInfo = FunctionShell.StartInfo(Context([]), "dotnet", Path.GetTempPath(), "--info");

        Assert.Equal("en", startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"]);
        Assert.Equal(65001, startInfo.StandardOutputEncoding?.CodePage);
        Assert.Equal(65001, startInfo.StandardErrorEncoding?.CodePage);
    }

    [Fact]
    public void ARunVariable_WinsOverTheLanguageOfTheAgent()
    {
        var startInfo = FunctionShell.StartInfo(
            Context(new Dictionary<string, string> { ["DOTNET_CLI_UI_LANGUAGE"] = "de" }), "dotnet", Path.GetTempPath());

        Assert.Equal("de", startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"]);
    }

    private static PipelineFunctionContext Context(Dictionary<string, string> runVariables) => new(
        PipelineFunctionCatalog.EnsureNodeRuntime, Path.GetTempPath(), new Dictionary<string, string>(), runVariables,
        (_, _) => Task.CompletedTask);
}
