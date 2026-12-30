// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>Recette R-33: "Tester le mot de passe du coffre" picks the vault and the key, posts no password, runs under
/// the veil and says Accepté or Refusé from the task's AUTH line with what it means; a task that gave no answer is never
/// shown as either. The mailbox row offers it in its menu, greyed below helper version 7.</summary>
public sealed class MailVaultPasswordTestDialogTests : BunitContext
{
    private static readonly VaultDto Prod = new() { Id = 4, Name = "wordmorrow.prod", ProjectName = "Wordmorrow" };
    private static readonly MailAccountDto Account = new() { Id = 9, Email = "wordmorrow@example.com", IsActive = true };
    private const string TestRoute = "mail/accounts/9/vault-password/test";

    private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;
    private readonly BunitTestHelper.TestHandler _handler;

    public MailVaultPasswordTestDialogTests()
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

    private TaskTrackerService Tracker => Services.GetRequiredService<TaskTrackerService>();
    private ImmediateDialogService DialogService => (ImmediateDialogService)Services.GetRequiredService<LyraDialogService>();

    private IRenderedComponent<MailVaultPasswordTestDialog> RenderDialog(params VaultDto[] vaults)
    {
        var cut = Render<MailVaultPasswordTestDialog>(p => p
            .Add(x => x.ServerId, 10)
            .Add(x => x.Account, Account)
            .Add(x => x.WritableVaults, vaults));
        BunitTestHelper.Interactive(this);
        return cut;
    }

    private void StubQueue(int taskId) =>
        _handler.SetJsonResponse(HttpMethod.Post, TestRoute, new MailTaskQueuedDto { TaskId = taskId });

    private void StubOutput(int taskId, params string[] lines) =>
        _handler.SetJsonResponse($"api/logs/task/{taskId}",
            lines.Select((line, index) => new TaskLogDto { Id = index + 1, TaskId = taskId, Message = line }).ToList());

    private Task CompleteAsync(int taskId, TaskExecutionStatus status) =>
        Renderer.Dispatcher.InvokeAsync(() => Tracker.HandleTerminal(new TaskCompletedNotification
        {
            TaskId = taskId,
            ServerId = 10,
            TaskName = MailTaskNames.VaultPasswordTestPrefix + Account.Email,
            Status = status
        }));

    private static void Submit(IRenderedComponent<MailVaultPasswordTestDialog> cut) => cut.Find("form").Submit();

    [Fact]
    public async Task Accepted_RunsUnderTheVeil_PostsNoPassword_AndSaysWhatItMeans()
    {
        StubQueue(400);
        StubOutput(400, "AUTH\taccepted");
        var cut = RenderDialog(Prod);

        Assert.Equal("SMTP_PASSWORD", cut.Find("#mail-vault-test-key").GetAttribute("value"));
        Submit(cut);

        cut.WaitForAssertion(() => Assert.True(cut.Instance.Busy));
        Assert.True(Services.GetRequiredService<BusyVeil>().IsBusy);
        // The form stays mounted under the veil (no loader replaces it).
        Assert.NotNull(cut.Find("#mail-vault-test-key"));
        var post = Assert.Single(_handler.RequestDetails, request => request.Method == "POST" && request.Url.Contains(TestRoute, StringComparison.Ordinal));
        Assert.Contains("\"vaultId\":4", post.Body!, StringComparison.Ordinal);
        Assert.Contains("\"vaultKey\":\"SMTP_PASSWORD\"", post.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"password\"", post.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"newPassword\"", post.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/tasks/400", cut.Markup, StringComparison.Ordinal);

        await CompleteAsync(400, TaskExecutionStatus.Success);

        cut.WaitForAssertion(() => Assert.False(cut.Instance.Busy));
        Assert.False(Services.GetRequiredService<BusyVeil>().IsBusy);
        Assert.True(cut.Instance.Accepted);
        var accepted = cut.Find(".mail-vault-test-accepted").TextContent;
        Assert.Contains("Accepté", accepted, StringComparison.Ordinal);
        Assert.Contains("c'est sa propre valeur qui diffère", accepted, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".mail-vault-test-refused"));
        Assert.Equal(0, DialogService.CloseCount);
    }

    [Fact]
    public async Task Refused_SaysToChangeThePasswordWithGenerate()
    {
        StubQueue(401);
        StubOutput(401, "AUTH\trefused");
        var cut = RenderDialog(Prod);
        Submit(cut);
        cut.WaitForAssertion(() => Assert.True(cut.Instance.Busy));

        // mail-manage exits 3 on a refusal: the task ends failed, the AUTH line still answers.
        await CompleteAsync(401, TaskExecutionStatus.Failed);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mail-vault-test-refused")));
        Assert.False(cut.Instance.Accepted);
        var refused = cut.Find(".mail-vault-test-refused").TextContent;
        Assert.Contains("Refusé", refused, StringComparison.Ordinal);
        Assert.Contains("changez le mot de passe avec Générer", refused, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".mail-vault-test-accepted"));
    }

    [Fact]
    public async Task ATestThatGaveNoAnswer_IsNeverShownAsAcceptedOrRefused()
    {
        StubQueue(402);
        StubOutput(402, "dovecot could not test the password (doveadm exit 75)");
        var cut = RenderDialog(Prod);
        Submit(cut);
        cut.WaitForAssertion(() => Assert.True(cut.Instance.Busy));

        await CompleteAsync(402, TaskExecutionStatus.Failed);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mail-vault-test-failed")));
        Assert.Null(cut.Instance.Accepted);
        Assert.Contains("doveadm exit 75", cut.Find(".mail-vault-test-failed").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".mail-vault-test-accepted"));
        Assert.Empty(cut.FindAll(".mail-vault-test-refused"));
    }

    [Fact]
    public void AKeyTheVaultDoesNotHold_IsSaid_AndNothingRuns()
    {
        _handler.SetRawResponse(HttpMethod.Post, TestRoute, "{\"message\":\"The vault holds no secret named 'X'.\"}",
            "application/json", System.Net.HttpStatusCode.NotFound);
        var cut = RenderDialog(Prod);

        Submit(cut);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mail-vault-test-error")));
        Assert.Contains("aucun secret sous cette clé", cut.Find(".mail-vault-test-error").TextContent, StringComparison.Ordinal);
        Assert.False(cut.Instance.Busy);
        Assert.Null(cut.Instance.Accepted);
    }

    [Fact]
    public void WithoutAWritableVault_NothingCanBeTested()
    {
        var cut = RenderDialog();

        Assert.NotEmpty(cut.FindAll(".mail-vault-test-no-vault"));
        Assert.Empty(cut.FindAll("form"));
    }

    // --- The mailbox row's menu ---

    private IRenderedComponent<ServerMailSection> RenderSection(int helperVersion)
    {
        _handler.SetJsonResponse("api/servers/10/mail/domains", new PaginatedResult<MailDomainDto> { Items = [new() { Id = 1, Name = "example.com" }], TotalCount = 1 });
        _handler.SetJsonResponse("api/servers/10/mail/accounts", new PaginatedResult<MailAccountDto> { Items = [Account], TotalCount = 1 });
        _handler.SetJsonResponse("api/servers/10/mail/aliases", new PaginatedResult<MailAliasDto>());
        _handler.SetJsonResponse("api/servers/10/mail/diagnostics", new MailDiagnosticsDto());
        _handler.SetJsonResponse("api/vaults/writable", new PaginatedResult<VaultDto> { Items = [Prod], TotalCount = 1 });
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/servers/10/mail");
        var server = ServerTestData.MakeMailServer(true, true, true);
        server = server with { Mail = server.Mail with { HelperVersion = helperVersion } };
        var cut = Render<ServerMailSection>(p => p.Add(x => x.Server, server).Add(x => x.ServerId, server.Id));
        cut.WaitForAssertion(() => Assert.Contains(Account.Email, cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void Row_OffersTheTestInItsMenu_FromHelperVersionSeven()
    {
        var cut = RenderSection(MailVaultPasswordTestDialog.MinimumHelperVersion);

        var item = cut.FindMenuItem("Tester le mot de passe du coffre");

        Assert.NotNull(item);
        Assert.False(item!.HasAttribute("disabled") || item.GetAttribute("aria-disabled") == "true");
    }

    [Fact]
    public void Row_GreysTheTest_BelowHelperVersionSeven()
    {
        var cut = RenderSection(MailVaultPasswordTestDialog.MinimumHelperVersion - 1);

        var item = cut.FindMenuItem("Tester le mot de passe du coffre");

        Assert.NotNull(item);
        Assert.True(item!.HasAttribute("disabled") || item.GetAttribute("aria-disabled") == "true");
    }
}
