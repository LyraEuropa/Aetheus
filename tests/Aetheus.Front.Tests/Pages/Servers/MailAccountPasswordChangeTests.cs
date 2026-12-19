// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Reflection;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>The password change of an existing mail account offers the creation's choice: typed, or "Générer" into a
/// vault the user writes (SMTP_PASSWORD by default, the key rotated when the vault holds it). The dialog sends no
/// password on the generated path, and the section posts to the account's vault-password route and confirms with the
/// vault and the key, never a password.</summary>
public sealed class MailAccountPasswordChangeTests : BunitContext
{
    private static readonly MailDomainDto ExampleCom = new() { Id = 1, Name = "example.com" };
    private static readonly VaultDto Prod = new() { Id = 4, Name = "wordmorrow.prod", ProjectName = "Wordmorrow" };
    private static readonly MailAccountDto Account = new() { Id = 9, Email = "wordmorrow@example.com", IsActive = true };

    private const string AddressInput = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-3";
    private const string QuotaInput = "#oe-pages-servers-serverdetailsections-mailoperationdialog-numeric-1";
    private const string SourceBar = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-23";
    private const string VaultPicker = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-24";
    private const string KeyInput = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-25";
    private const string PasswordInput = "#oe-formfield-pages-servers-serverdetailsections-mailoperationdialog-4";

    private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;
    private readonly BunitTestHelper.TestHandler _handler;

    public MailAccountPasswordChangeTests()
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
            .Add(x => x.Mode, MailDialogMode.ChangePassword)
            .Add(x => x.Model, new MailDialogModel { Email = Account.Email })
            .Add(x => x.WritableVaults, vaults));
        BunitTestHelper.Interactive(this);
        return cut;
    }

    private static void ChooseGenerate(IRenderedComponent<MailOperationDialog> cut) =>
        cut.Find(SourceBar).QuerySelectorAll("[role=radio]").Single(option => option.TextContent.Contains("Générer", StringComparison.Ordinal)).Click();

    [Fact]
    public void Dialog_AsksNoAddressNorQuota_TypingIsTheDefault_AndGenerateOffersTheVaultAndTheDefaultKey()
    {
        var cut = RenderDialog(Prod);

        Assert.Empty(cut.FindAll(AddressInput));
        Assert.Empty(cut.FindAll(QuotaInput));
        Assert.NotNull(cut.Find(PasswordInput));
        Assert.Contains("Changer le mot de passe", cut.Find("button[type=submit]").TextContent, StringComparison.Ordinal);

        ChooseGenerate(cut);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(PasswordInput)));
        Assert.Contains("wordmorrow.prod (Wordmorrow)", cut.Find(VaultPicker).QuerySelectorAll("option").Select(option => option.TextContent.Trim()));
        Assert.Equal("SMTP_PASSWORD", cut.Find(KeyInput).GetAttribute("value"));
        // The key's "?" says a key already in the vault is rotated, not refused as on a creation.
        Assert.Contains("rotation", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_Generate_ClosesWithTheSingleVaultAndTheKey_AndNoPassword()
    {
        var cut = RenderDialog(Prod);
        ChooseGenerate(cut);

        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Equal(1, DialogService.CloseCount));
        var result = Assert.IsType<MailDialogModel>(DialogService.LastCloseResult);
        Assert.True(result.GeneratePassword);
        Assert.Equal(string.Empty, result.Password);
        Assert.Equal(4, result.VaultId);
        Assert.Equal("SMTP_PASSWORD", result.VaultKey);
        Assert.Equal(Account.Email, result.Email);
    }

    [Fact]
    public void Dialog_Typed_WithoutAPassword_IsRefused_AndNothingCloses()
    {
        var cut = RenderDialog(Prod);

        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("validation-message", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(0, DialogService.CloseCount);
    }

    // --- The section: the row's "Changer le mot de passe" ---

    private IRenderedComponent<ServerMailSection> RenderSection()
    {
        _handler.SetJsonResponse("api/servers/10/mail/domains", new PaginatedResult<MailDomainDto> { Items = [ExampleCom], TotalCount = 1 });
        _handler.SetJsonResponse("api/servers/10/mail/accounts", new PaginatedResult<MailAccountDto> { Items = [Account], TotalCount = 1 });
        _handler.SetJsonResponse("api/servers/10/mail/aliases", new PaginatedResult<MailAliasDto>());
        _handler.SetJsonResponse("api/servers/10/mail/diagnostics", new MailDiagnosticsDto());
        _handler.SetJsonResponse("api/vaults/writable", new PaginatedResult<VaultDto> { Items = [Prod], TotalCount = 1 });
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/servers/10/mail");
        var server = ServerTestData.MakeMailServer(true, true, true);
        return Render<ServerMailSection>(p => p.Add(x => x.Server, server).Add(x => x.ServerId, server.Id));
    }

    private static Task ChangePassword(IRenderedComponent<ServerMailSection> cut)
    {
        var method = typeof(ServerMailSection).GetMethod("ChangeAccountPasswordAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return cut.InvokeAsync(() => (Task)method.Invoke(cut.Instance, [Account])!);
    }

    [Fact]
    public async Task Section_GeneratePath_PostsNoPassword_ToTheAccountRoute_AndConfirmsTheRotation()
    {
        var cut = RenderSection();
        _handler.SetJsonResponse(HttpMethod.Post, "mail/accounts/9/vault-password", new MailAccountPasswordInVaultDto
        {
            Account = Account,
            VaultId = 4,
            VaultName = "wordmorrow.prod",
            VaultKey = "SMTP_PASSWORD",
            RotatedExisting = true
        });
        DialogService.OpenResult = new MailDialogModel
        {
            Mode = MailDialogMode.ChangePassword,
            Email = Account.Email,
            GeneratePassword = true,
            VaultId = 4,
            VaultKey = "SMTP_PASSWORD"
        };

        await ChangePassword(cut);

        Assert.Equal(MailDialogMode.ChangePassword, DialogService.LastParameters!["Mode"]);
        Assert.Contains(Account.Email, DialogService.LastTitle, StringComparison.Ordinal);
        Assert.Equal(new[] { Prod.Id }, ((IReadOnlyList<VaultDto>)DialogService.LastParameters["WritableVaults"]!).Select(vault => vault.Id));
        var post = Assert.Single(_handler.RequestDetails, request => request.Method == "POST" && request.Url.Contains("accounts/9/vault-password", StringComparison.Ordinal));
        Assert.DoesNotContain("\"password\"", post.Body!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"newPassword\"", post.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"vaultId\":4", post.Body, StringComparison.Ordinal);
        Assert.Contains("\"vaultKey\":\"SMTP_PASSWORD\"", post.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "PUT");
        var toast = Assert.Single(Services.Toasts());
        Assert.Equal(OmniSeverity.Success, toast.Severity);
        var text = $"{toast.Summary} {toast.Detail}";
        Assert.Contains("wordmorrow.prod", text, StringComparison.Ordinal);
        Assert.Contains("SMTP_PASSWORD", text, StringComparison.Ordinal);
        Assert.Contains("rotation", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Section_TypedPath_PutsTheNewPassword_OnTheAccount()
    {
        var cut = RenderSection();
        _handler.SetJsonResponse(HttpMethod.Put, "mail/accounts/9", Account);
        DialogService.OpenResult = new MailDialogModel
        {
            Mode = MailDialogMode.ChangePassword,
            Email = Account.Email,
            Password = "Typed-by-the-user-42"
        };

        await ChangePassword(cut);

        var put = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT" && request.Url.Contains("mail/accounts/9", StringComparison.Ordinal));
        Assert.Contains("\"newPassword\":\"Typed-by-the-user-42\"", put.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain(_handler.RequestDetails, request => request.Url.Contains("vault-password", StringComparison.Ordinal));
        Assert.Contains(Services.Toasts(), toast => toast.Severity == OmniSeverity.Success);
    }

    [Fact]
    public async Task Section_GenerateFailingAfterTheQueue_SaysToGenerateAgain()
    {
        var cut = RenderSection();
        _handler.SetRawResponse(HttpMethod.Post, "mail/accounts/9/vault-password",
            "{\"message\":\"An unexpected error occurred.\"}", "application/json", System.Net.HttpStatusCode.InternalServerError);
        DialogService.OpenResult = new MailDialogModel
        {
            Mode = MailDialogMode.ChangePassword,
            Email = Account.Email,
            GeneratePassword = true,
            VaultId = 4,
            VaultKey = "SMTP_PASSWORD"
        };

        await ChangePassword(cut);

        Assert.Contains(Services.Toasts(), toast => toast.Severity == OmniSeverity.Danger
            && $"{toast.Summary} {toast.Detail}".Contains("générez à nouveau", StringComparison.Ordinal));
    }
}
