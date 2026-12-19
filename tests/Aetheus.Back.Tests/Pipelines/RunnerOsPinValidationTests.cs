// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-34 (user order of 2026-12-13): a stage bound to one system is an exception that says why, next to it. The validator
/// flags an <c>os: linux</c> or <c>os: windows</c> without <c>os_reason</c>, an <c>os_reason</c> beside no pin, and host
/// <c>shell:</c> steps that name no shell (they would run under bash on Linux and under PowerShell on Windows once the
/// stage may go to any agent). A stage that names no OS, or <c>os: any</c>, needs no reason. Definitions are inline
/// YAML; no test reads the repository's <c>.pipeline</c> files (user decision of 2026-10-13).
/// </summary>
public sealed class RunnerOsPinValidationTests
{
    private static (List<string> Errors, List<string> Warnings) Validate(string yaml)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        PipelineDefinitionValidator.ValidateStages(
            YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml), errors, warnings);
        return (errors, warnings);
    }

    [Fact]
    public void APinWithoutReason_IsRejected_WithTheStageAndTheWayOut()
    {
        var (_, warnings) = Validate("""
            name: ci
            stages:
              - name: Build images
                os: linux
                steps:
                  - name: build
                    type: dotnet-test
            """);

        var finding = Assert.Single(warnings, warning => warning.Contains("os_reason", StringComparison.Ordinal));
        Assert.Contains("Stage 'Build images'", finding, StringComparison.Ordinal);
        Assert.Contains("os 'linux'", finding, StringComparison.Ordinal);
        Assert.Contains("remove os", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void AWindowsPinWithoutReason_IsRejectedToo()
    {
        var (_, warnings) = Validate("""
            name: maui
            stages:
              - name: Package
                os: windows
                steps:
                  - name: pack
                    type: dotnet-test
            """);

        Assert.Contains(warnings, warning => warning.Contains("os 'windows'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("os_reason: \"\"")]
    [InlineData("os_reason: linux")]
    public void AnEmptyOrTooShortReason_SaysNothing_AndIsRejected(string reason)
    {
        var (_, warnings) = Validate($"""
            name: ci
            stages:
              - name: Build images
                os: linux
                {reason}
                steps:
                  - name: build
                    type: dotnet-test
            """);

        Assert.Contains(warnings, warning => warning.Contains("say why in os_reason", StringComparison.Ordinal));
    }

    [Fact]
    public void APinWithItsReason_IsAccepted()
    {
        var (errors, warnings) = Validate("""
            name: ci
            stages:
              - name: Build images
                os: linux
                os_reason: docker buildx and setsid build the production images on the host
                steps:
                  - name: build
                    shell: docker buildx build .
            """);

        Assert.Empty(errors);
        Assert.DoesNotContain(warnings, warning => warning.Contains("os_reason", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, warning => warning.Contains("name no shell", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("os: any")]
    [InlineData("os: \"${{ parameters.agentOs }}\"")]
    public void NoPin_AnyOrARunParameter_NeedsNoReason(string os)
    {
        var (_, warnings) = Validate($"""
            name: ci
            parameters:
              - name: agentOs
                type: choice
                default: linux
                allowed_values: [linux, windows]
            stages:
              - name: Unit tests
                {os}
                steps:
                  - name: test
                    type: dotnet-test
            """);

        Assert.DoesNotContain(warnings, warning => warning.Contains("os_reason", StringComparison.Ordinal));
    }

    [Fact]
    public void AJobPin_IsCheckedAsTheJob_AndAJobInheritsTheStageReason()
    {
        var (_, warnings) = Validate("""
            name: ci
            stages:
              - name: Build
                os: linux
                os_reason: the linux-x64 tarball keeps the Unix file modes of the agent
                jobs:
                  - name: Inherits
                    steps:
                      - name: pack
                        type: dotnet-test
                  - name: Pins windows
                    os: windows
                    steps:
                      - name: pack
                        type: dotnet-test
            """);

        var finding = Assert.Single(warnings, warning => warning.Contains("os_reason", StringComparison.Ordinal));
        Assert.Contains("Stage 'Pins windows'", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOsMatrixAxis_IsNotAPin()
    {
        var (_, warnings) = Validate("""
            name: ci
            stages:
              - name: Unit tests
                matrix:
                  os: [linux, windows]
                steps:
                  - name: test
                    type: dotnet-test
            """);

        Assert.DoesNotContain(warnings, warning => warning.Contains("os_reason", StringComparison.Ordinal));
    }

    [Fact]
    public void AReasonBesideNoPin_IsFlagged()
    {
        var (_, warnings) = Validate("""
            name: ci
            stages:
              - name: Unit tests
                os_reason: this used to need the Linux agent
                steps:
                  - name: test
                    type: dotnet-test
            """);

        Assert.Contains(warnings, warning => warning.Contains("pins no OS", StringComparison.Ordinal));
    }

    [Fact]
    public void HostShellStepsWithoutOs_MustNameTheirShell()
    {
        var (_, warnings) = Validate("""
            name: ci
            stages:
              - name: Merge coverage
                steps:
                  - name: merge
                    shell: set -eu; echo merged
            """);

        var finding = Assert.Single(warnings, warning => warning.Contains("name no shell", StringComparison.Ordinal));
        Assert.Contains("demands: [shell.posix]", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("demands: [shell.posix]")]
    [InlineData("demands: [shell.powershell]")]
    [InlineData("agent: build-host-01.example")]
    [InlineData("isolation:\n      mode: container\n      image: alpine:3.20")]
    public void HostShellStepsThatNameTheirShell_OrRunInAContainer_AreAccepted(string requirement)
    {
        var (_, warnings) = Validate($"""
            name: ci
            stages:
              - name: Merge coverage
                {requirement}
                steps:
                  - name: merge
                    shell: echo merged
            """);

        Assert.DoesNotContain(warnings, warning => warning.Contains("name no shell", StringComparison.Ordinal));
    }
}
