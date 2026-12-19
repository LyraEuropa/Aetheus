// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using System.Reflection;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>"Générer" in the add-account dialog: the password field gives way to a vault (only those the user writes)
/// and a key, the dialog sends no password, and the section posts to the vault-password route and confirms with the
/// vault and the key, never a password.</summary>
public sealed class MailOperationDialogVaultPasswordTests : BunitContext
{
    private static readonly MailDomainDto ExampleCom = new() { Id = 1, Name = "example.com" };
    private static readonly VaultDto Prod = new() { Id = 4, Name = "wordmorrow.prod", ProjectName = "Wordmorrow" };
    private static readonly VaultDto Staging = new() { Id = 5, Name = "wordmorrow.staging" };

    private const string SourceBar = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-23";
    private const string VaultPicker = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-24";
    private const string KeyInput = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-25";
    private const string PasswordInput = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-4";

    private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;
    private readonly BunitTestHelper.TestHandler _handler;

    public MailOperationDialogVaultPasswordTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        Services.AddSingleton(MailOperationDialogValidationTests.RealLocalizer());
    }

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentUICulture = _previousUiCulture;
        CultureInfo.CurrentCulture = _previousCulture;
        base.Dispose(disposing);
    }

    private ImmediateDialogService DialogService => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    private IRenderedComponent<MailOperationDialog> RenderDialog(params VaultDto[] vaults)
    {
        var cut = Render<MailOperationDialog>(p => p
            .Add(x => x.Mode, MailDialogMode.AddAccount)
            .Add(x => x.Model, new MailDialogModel { Email = "wordmorrow" })
            .Add(x => x.Domains, new[] { ExampleCom })
            .Add(x => x.WritableVaults, vaults));
        BunitTestHelper.Interactive(this);
        return cut;
    }

    private static void ChooseGenerate(IRenderedComponent<MailOperationDialog> cut) =>
        cut.Find(SourceBar).QuerySelectorAll("[role=radio]").Single(option => option.TextContent.Contains("Générer", StringComparison.Ordinal)).Click();

    [Fact]
    public void Typing_IsTheDefault_AndGenerate_ReplacesThePasswordByAStarredVaultAndKey()
    {
        var cut = RenderDialog(Prod, Staging);

        Assert.NotNull(cut.Find(PasswordInput));
        ChooseGenerate(cut);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(PasswordInput)));
        var options = cut.Find(VaultPicker).QuerySelectorAll("option").Select(option => option.TextContent.Trim()).ToList();
        Assert.Contains("wordmorrow.prod (Wordmorrow)", options);
        Assert.Contains("wordmorrow.staging", options);
        Assert.Equal("SMTP_PASSWORD", cut.Find(KeyInput).GetAttribute("value"));
        var required = cut.FindAll("label.omni-label--required").Select(label => label.TextContent).ToList();
        Assert.Contains(required, text => text.Contains("Coffre", StringComparison.Ordinal));
        Assert.Contains(required, text => text.Contains("Clé du secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_WithoutAVaultPicked_IsRefused_AndNothingCloses()
    {
        var cut = RenderDialog(Prod, Staging);
        ChooseGenerate(cut);

        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("validation-message", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(0, DialogService.CloseCount);
    }

    [Fact]
    public void Generate_ClosesWithTheVaultAndKey_AndNoPassword()
    {
        var cut = RenderDialog(Prod);
        ChooseGenerate(cut);
        cut.Find(KeyInput).Input("MAIL_PASSWORD");

        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Equal(1, DialogService.CloseCount));
        var result = Assert.IsType<MailDialogModel>(DialogService.LastCloseResult);
        Assert.True(result.GeneratePassword);
        Assert.Equal(string.Empty, result.Password);
        Assert.Equal(4, result.VaultId);
        Assert.Equal("MAIL_PASSWORD", result.VaultKey);
        Assert.Equal("wordmorrow@example.com", result.Email);
    }

    [Fact]
    public void Generate_WhenTheUserWritesNoVault_SaysSo()
    {
        var cut = RenderDialog();
        ChooseGenerate(cut);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".mail-vault-none")));
        Assert.Empty(cut.FindAll(VaultPicker));
    }

    // --- The section: the generated path posts no password and confirms with the vault and the key ---

    private IRenderedComponent<ServerMailSection> RenderSection()
    {
        _handler.SetJsonResponse("api/servers/10/mail/domains", new PaginatedResult<MailDomainDto> { Items = [ExampleCom], TotalCount = 1 });
        _handler.SetJsonResponse("api/servers/10/mail/accounts", new PaginatedResult<MailAccountDto>());
        _handler.SetJsonResponse("api/servers/10/mail/aliases", new PaginatedResult<MailAliasDto>());
        _handler.SetJsonResponse("api/servers/10/mail/diagnostics", new MailDiagnosticsDto());
        _handler.SetJsonResponse("api/vaults/writable", new PaginatedResult<VaultDto> { Items = [Prod], TotalCount = 1 });
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/servers/10/mail");
        var server = ServerTestData.MakeMailServer(true, true, true);
        return Render<ServerMailSection>(p => p.Add(x => x.Server, server).Add(x => x.ServerId, server.Id));
    }

    private static Task OpenAddAccount(IRenderedComponent<ServerMailSection> cut)
    {
        var method = typeof(ServerMailSection).GetMethod("OpenAddAccountDialogAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return cut.InvokeAsync(() => (Task)method.Invoke(cut.Instance, [])!);
    }

    [Fact]
    public async Task Section_GeneratePath_PostsNoPassword_AndConfirmsWithTheVaultAndKey()
    {
        var cut = RenderSection();
        _handler.SetJsonResponse(HttpMethod.Post, "mail/accounts/vault-password", new MailAccountWithVaultPasswordDto
        {
            Account = new MailAccountDto { Id = 9, Email = "wordmorrow@example.com" },
            VaultId = 4,
            VaultName = "wordmorrow.prod",
            VaultKey = "SMTP_PASSWORD"
        });
        DialogService.OpenResult = new MailDialogModel
        {
            Mode = MailDialogMode.AddAccount,
            Email = "wordmorrow@example.com",
            GeneratePassword = true,
            VaultId = 4,
            VaultKey = "SMTP_PASSWORD"
        };

        await OpenAddAccount(cut);

        Assert.Equal(new[] { Prod.Id }, ((IReadOnlyList<VaultDto>)DialogService.LastParameters!["WritableVaults"]!).Select(vault => vault.Id));
        var post = Assert.Single(_handler.RequestDetails, request => request.Method == "POST" && request.Url.Contains("vault-password", StringComparison.Ordinal));
        Assert.DoesNotContain("\"password\"", post.Body!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"vaultId\":4", post.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST" && request.Url.EndsWith("mail/accounts", StringComparison.Ordinal));
        var toast = Assert.Single(Services.Toasts());
        Assert.Equal(OmniSeverity.Success, toast.Severity);
        var text = $"{toast.Summary} {toast.Detail}";
        Assert.Contains("wordmorrow.prod", text, StringComparison.Ordinal);
        Assert.Contains("SMTP_PASSWORD", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Section_KeyAlreadyInTheVault_SaysItInFrench()
    {
        var cut = RenderSection();
        _handler.SetRawResponse(HttpMethod.Post, "mail/accounts/vault-password",
            "{\"message\":\"The vault already holds a secret named 'SMTP_PASSWORD'.\",\"code\":\"VaultSecretKeyExists\"}", "application/json", HttpStatusCode.Conflict);
        DialogService.OpenResult = new MailDialogModel
        {
            Mode = MailDialogMode.AddAccount,
            Email = "wordmorrow@example.com",
            GeneratePassword = true,
            VaultId = 4,
            VaultKey = "SMTP_PASSWORD"
        };

        await OpenAddAccount(cut);

        Assert.Contains(Services.Toasts(), toast => toast.Severity == OmniSeverity.Danger
            && $"{toast.Summary} {toast.Detail}".Contains("Le coffre contient déjà la clé SMTP_PASSWORD", StringComparison.Ordinal));
    }
}
