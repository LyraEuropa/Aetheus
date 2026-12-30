// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;

namespace Aetheus.Agent.Core.Executors;

/// <summary>
/// D22-WLANG: the language and the encoding of what the .NET tools of a step write, the same on every host. On a French
/// Windows <c>dotnet test</c> prints "Échoué" or "échec" where the steps look for "Failed" or "failed": the failed tests
/// were neither named nor rerun. Applied by every launcher of a step's tools (shell steps, <c>dotnet-test</c>,
/// pipeline functions), before the step's own variables, so a step can still ask for another language.
/// </summary>
internal static class DotnetToolOutput
{
    /// <summary>Read by the .NET CLI, and handed by it to MSBuild, VSTest and Microsoft.Testing.Platform.</summary>
    internal const string LanguageVariable = "DOTNET_CLI_UI_LANGUAGE";
    internal const string Language = "en";

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>English messages, read as the UTF-8 the .NET CLI writes: without this the agent, a service without a
    /// console, decodes them with the code page of the host. Both output streams must be redirected.</summary>
    internal static void UseEnglishUtf8(ProcessStartInfo startInfo)
    {
        startInfo.Environment[LanguageVariable] = Language;
        startInfo.StandardOutputEncoding = Utf8WithoutBom;
        startInfo.StandardErrorEncoding = Utf8WithoutBom;
    }
}
