// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The output of real <c>dotnet build</c> runs (SDK 11.0.101) of one project with two warnings, one of them without a digit in
/// its code. Only the project's directory was replaced, by <c>{ROOT}</c>.
/// </summary>
internal static class RealBuildLogs
{
    /// <summary><c>dotnet build</c></summary>
    public static readonly string[] Console =
    [
        "  Determining projects to restore...",
        "  Restored {ROOT}\\zz.csproj (in 39 ms).",
        "{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "  zz -> {ROOT}\\bin\\Debug\\net11.0\\zz.dll",
        "",
        "Build succeeded.",
        "",
        "{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "    2 Warning(s)",
        "    0 Error(s)",
        "",
        "Time Elapsed 00:00:02.27"
    ];

    /// <summary><c>dotnet build, DOTNET_CLI_UI_LANGUAGE=fr</c></summary>
    public static readonly string[] ConsoleFrench =
    [
        "  Identification des projets à restaurer...",
        "  Restauration effectuée de {ROOT}\\zz.csproj (en 36 ms).",
        "{ROOT}\\Thing.cs(4,21): warning CS0168: La variable 'unused' est déclarée, mais jamais utilisée [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Définissez la propriété MSBuild 'GenerateDocumentationFile' sur 'true' dans le fichier projet pour activer IDE0005 (supprimer les utilisations/importations inutiles) lors de la construction (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "  zz -> {ROOT}\\bin\\Debug\\net11.0\\zz.dll",
        "",
        "La génération a réussi.",
        "",
        "{ROOT}\\Thing.cs(4,21): warning CS0168: La variable 'unused' est déclarée, mais jamais utilisée [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Définissez la propriété MSBuild 'GenerateDocumentationFile' sur 'true' dans le fichier projet pour activer IDE0005 (supprimer les utilisations/importations inutiles) lors de la construction (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "    2 Avertissement(s)",
        "    0 Erreur(s)",
        "",
        "Temps écoulé 00:00:02.06"
    ];

    /// <summary><c>dotnet build -v quiet</c></summary>
    public static readonly string[] Quiet =
    [
        "{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "",
        "Build succeeded.",
        "",
        "{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "    2 Warning(s)",
        "    0 Error(s)",
        "",
        "Time Elapsed 00:00:01.55"
    ];

    /// <summary><c>dotnet build -m -clp:ForceConsoleColor</c></summary>
    public static readonly string[] Colours =
    [
        "  Determining projects to restore...",
        "  Restored {ROOT}\\zz.csproj (in 41 ms).",
        "\u001b[33;1m{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "\u001b[m\u001b[33;1mCSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "\u001b[m  zz -> {ROOT}\\bin\\Debug\\net11.0\\zz.dll",
        "\u001b[32;1m",
        "Build succeeded.",
        "\u001b[m",
        "\u001b[33;1m{ROOT}\\Thing.cs(4,21): warning CS0168: The variable 'unused' is declared but never used [{ROOT}\\zz.csproj]",
        "CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640) [{ROOT}\\zz.csproj]",
        "\u001b[m\u001b[33;1m    2 Warning(s)",
        "\u001b[m    0 Error(s)",
        "\u001b[m",
        "Time Elapsed 00:00:01.41"
    ];

    /// <summary><c>dotnet build --tl:on</c></summary>
    public static readonly string[] Terminal =
    [
        "\u001b]9;4;3;\u001b\\Restore complete (0,6s)",
        "  zz \u001b[36;1mnet11.0\u001b[m \u001b[33;1msucceeded with 2 warning(s)\u001b[m (1,9s) → \u001b]8;;file:///{ROOT}/bin/Debug/net11.0\u001b\\bin\\Debug\\net11.0\\zz.dll\u001b]8;;\u001b\\",
        "    {ROOT}\\\u001b[1mThing.cs\u001b[m(4,21): \u001b[33;1mwarning\u001b[m \u001b[33;1mCS0168\u001b[m: The variable 'unused' is declared but never used",
        "    CSC : \u001b[33;1mwarning\u001b[m \u001b[33;1mEnableGenerateDocumentationFile\u001b[m: Set MSBuild property 'GenerateDocumentationFile' to 'true' in project file to enable IDE0005 (Remove unnecessary usings/imports) on build (https://github.com/dotnet/roslyn/issues/41640)",
        "",
        "Build \u001b[33;1msucceeded with 2 warning(s)\u001b[m in 3,0s",
        "\u001b]9;4;0;\u001b\\"
    ];

    /// <summary><c>dotnet build --tl:on, DOTNET_CLI_UI_LANGUAGE=fr</c></summary>
    public static readonly string[] TerminalFrench =
    [
        "\u001b]9;4;3;\u001b\\Restauration terminée (0,3s)",
        "  zz \u001b[36;1mnet11.0\u001b[m \u001b[33;1ma réussi avec 2 avertissement(s)\u001b[m (1,5s) → \u001b]8;;file:///{ROOT}/bin/Debug/net11.0\u001b\\bin\\Debug\\net11.0\\zz.dll\u001b]8;;\u001b\\",
        "    {ROOT}\\\u001b[1mThing.cs\u001b[m(4,21): \u001b[33;1mwarning\u001b[m \u001b[33;1mCS0168\u001b[m: La variable 'unused' est déclarée, mais jamais utilisée",
        "    CSC : \u001b[33;1mwarning\u001b[m \u001b[33;1mEnableGenerateDocumentationFile\u001b[m: Définissez la propriété MSBuild 'GenerateDocumentationFile' sur 'true' dans le fichier projet pour activer IDE0005 (supprimer les utilisations/importations inutiles) lors de la construction (https://github.com/dotnet/roslyn/issues/41640)",
        "",
        "Générer \u001b[33;1ma réussi avec 2 avertissement(s)\u001b[m dans 2,2s",
        "\u001b]9;4;0;\u001b\\"
    ];
}
