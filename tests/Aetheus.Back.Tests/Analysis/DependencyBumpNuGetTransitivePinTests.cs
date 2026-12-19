// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.DependencyBump;
using static Aetheus.Back.Tests.Analysis.DependencyBumpTestKit;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// O-23: the pin of a NuGet package that only comes in through another package. With central package management the central file gets the
/// version (and the transitive pinning property when the repository does not set it); without it the one project of the lock file gets an
/// explicit reference. What would need a guess is refused with the exact line to add by hand, and nothing is written.
/// </summary>
public sealed class DependencyBumpNuGetTransitivePinTests
{
    private const string Lock = "src/App/packages.lock.json";
    private const string LockText = """{"version":2,"dependencies":{"net10.0":{"Vulnerable.Lib":{"type":"Transitive","resolved":"1.1.0"}}}}""";
    private const string Pinning = "<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>";

    // The texts are compared with LF line ends whatever the checkout does to this file.
    private static readonly string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="Alpha.Lib" Version="2.0.0" />
            <PackageReference Include="Zeta.Lib" Version="3.0.0" />
          </ItemGroup>
        </Project>
        """.ReplaceLineEndings("\n");

    private static string Central(string properties, string items) => $"""
        <Project>
          <PropertyGroup>
            <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>{properties}
          </PropertyGroup>
          <ItemGroup>
            <PackageVersion Include="Alpha.Lib" Version="2.0.0" />{items}
            <PackageVersion Include="Zeta.Lib" Version="3.0.0" />
          </ItemGroup>
        </Project>
        """.ReplaceLineEndings("\n");

    private static DependencyBumpResult PinCentral(string central) =>
        Plan(Request("NuGet", "Vulnerable.Lib", "1.1.0", "1.2.0", Lock),
            ("Directory.Packages.props", central), ("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Alpha.Lib\" /></ItemGroup></Project>"),
            (Lock, LockText));

    [Fact]
    public void Central_WithoutThePinningProperty_AddsTheVersionInItsSortedPlace_AndThePropertyBesideTheCentralOne()
    {
        var original = Central("", "");

        var result = PinCentral(original);

        Assert.Equal(DependencyBumpOutcome.NeedsPackageManager, result.Outcome);
        var edit = Assert.Single(result.Edits);
        Assert.Equal("Directory.Packages.props", edit.Path);
        var expected = Central(
            "\n    " + Pinning,
            "\n    <PackageVersion Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />");
        Assert.Equal(expected, edit.Content);
        Assert.Equal(2, edit.Changes.Count);
        Assert.Equal(Lock, Assert.Single(result.LockRefreshes).LockFile);
    }

    [Fact]
    public void Central_WithPinningAlreadyOn_AddsOnlyTheVersion()
    {
        var original = Central("\n    " + Pinning, "");

        var result = PinCentral(original);

        var edit = Assert.Single(result.Edits);
        Assert.Equal(Central("\n    " + Pinning, "\n    <PackageVersion Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />"), edit.Content);
        Assert.Equal(1, CountOf(edit.Content, "CentralPackageTransitivePinningEnabled>true<"));
        Assert.Single(edit.Changes);
    }

    [Fact]
    public void Central_WithAnOlderCentralVersion_RaisesIt_AndTurnsPinningOn()
    {
        // The central version only reached direct references until now: the lock resolved 1.1.0 through another package.
        var original = Central("", "\n    <PackageVersion Include=\"Vulnerable.Lib\" Version=\"1.0.0\" />");

        var result = PinCentral(original);

        var edit = Assert.Single(result.Edits);
        Assert.Equal(Central("\n    " + Pinning, "\n    <PackageVersion Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />"), edit.Content);
    }

    [Fact]
    public void Central_WithPinningTurnedOffOnPurpose_IsRefused_WithTheLinesToAddByHand()
    {
        var result = PinCentral(Central("\n    <CentralPackageTransitivePinningEnabled>false</CentralPackageTransitivePinningEnabled>", ""));

        AssertRefused(result, DependencyBumpRefusal.NotPinnable);
        Assert.Contains("false", result.Reason, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />", result.ManualFix, StringComparison.Ordinal);
        Assert.Contains(Pinning, result.ManualFix, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutCentralManagement_TheOneProjectGetsAnExplicitReference_InItsSortedPlace()
    {
        var result = Plan(Request("NuGet", "Vulnerable.Lib", "1.1.0", "1.2.0", Lock), ("src/App/App.csproj", Project), (Lock, LockText));

        Assert.Equal(DependencyBumpOutcome.NeedsPackageManager, result.Outcome);
        var edit = Assert.Single(result.Edits);
        Assert.Equal("src/App/App.csproj", edit.Path);
        Assert.Equal(
            Project.Replace("    <PackageReference Include=\"Zeta.Lib\"",
                "    <PackageReference Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />\n    <PackageReference Include=\"Zeta.Lib\"", StringComparison.Ordinal),
            edit.Content);
        Assert.Equal(Lock, Assert.Single(result.LockRefreshes).LockFile);
        Assert.Contains("explicit reference", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutCentralManagement_TwoProjectsBesideTheLock_AreNotGuessedBetween()
    {
        var result = Plan(Request("NuGet", "Vulnerable.Lib", "1.1.0", "1.2.0", Lock),
            ("src/App/App.csproj", Project), ("src/App/Other.csproj", Project), (Lock, LockText));

        AssertRefused(result, DependencyBumpRefusal.NotPinnable);
        Assert.Contains("<PackageReference Include=\"Vulnerable.Lib\" Version=\"1.2.0\" />", result.ManualFix, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutCentralManagement_AProjectThatDeclaresThePackageAtAnotherVersion_IsNotGivenASecondReference()
    {
        var project = Project.Replace("Alpha.Lib\" Version=\"2.0.0\"", "Vulnerable.Lib\" Version=\"1.0.0\"", StringComparison.Ordinal);

        var result = Plan(Request("NuGet", "Vulnerable.Lib", "1.1.0", "1.2.0", Lock), ("src/App/App.csproj", project), (Lock, LockText));

        AssertRefused(result, DependencyBumpRefusal.NotPinnable);
        Assert.Contains("already declares", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Evil\" Condition=\"true")]
    [InlineData("Evil><Target Name=\"x\"/><x")]
    [InlineData("Evil&amp;")]
    public void TheInsertion_NeverWritesAValueThatCouldLeaveItsAttribute(string name)
    {
        Assert.Null(MsBuildInsertion.AddItem(Project, "PackageReference", name, "1.2.0", out var error));
        Assert.Contains("not written", error, StringComparison.Ordinal);
        Assert.Null(MsBuildInsertion.AddItem(Project, "PackageReference", "Safe.Lib", name, out _));
    }

    [Fact]
    public void ANameThatIsNotANuGetId_IsRefusedBeforeAnyFileIsRead()
    {
        var result = Plan(Request("NuGet", "Evil\" Condition=\"true", "1.1.0", "1.2.0", Lock), ("src/App/App.csproj", Project), (Lock, LockText));

        AssertRefused(result, DependencyBumpRefusal.InvalidRequest);
    }
}
