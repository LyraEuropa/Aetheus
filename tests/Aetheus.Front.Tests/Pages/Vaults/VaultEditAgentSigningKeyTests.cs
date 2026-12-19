// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Vaults;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages;

/// <summary>R-23 / ADR-063: the vault page's « Paire de clés de signature d'agent » entry asks the server to generate the pair
/// (the private key never reaches the browser) and asks for an explicit confirmation before replacing a key the vault holds.
/// Dialog.Confirm and Dialog.OpenAsync wait for a dialog host that bUnit does not have, so a test observes what was sent before
/// them and that nothing was sent while a confirmation is pending.</summary>
public class VaultEditAgentSigningKeyTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public VaultEditAgentSigningKeyTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [new ProjectDto { Id = 1, Name = "P" }], TotalCount = 1 });
    }

    private IRenderedComponent<VaultEdit> RenderVault(int id, params string[] keys)
    {
        _handler.SetJsonResponse($"api/vaults/{id}", new VaultDetailDto
        {
            Id = id,
            Name = "aetheus.agent",
            ProjectId = 1,
            ProjectName = "P",
            RowVersion = Guid.NewGuid(),
            Secrets = [.. keys.Select((key, index) => new VaultSecretDto { Id = index + 1, Key = key, CreatedAt = DateTime.UtcNow })]
        });
        var cut = Render<VaultEdit>(p => p.Add(x => x.Id, id));
        cut.WaitForAssertion(() => Assert.Contains("aetheus.agent", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private static Task Invoke(IRenderedComponent<VaultEdit> cut) =>
        cut.InvokeAsync(cut.Instance.GenerateAgentSigningKey);

    [Fact]
    public async Task VaultWithoutAKey_AsksTheServerToGenerateIt_WithoutReplacement()
    {
        _handler.SetJsonResponse("api/vaults/70/agent-signing-key", new AgentSigningKeyDto { PublicEntryJson = "{}", KeyId = new string('a', 32) });
        var cut = RenderVault(70, "OTHER_SECRET");

        // The call goes on to ask the dialog host to show the result, which bUnit never answers: only the request is awaited.
        _ = Invoke(cut);
        await _handler.WhenRequestedAsync(r => r.Method == "POST" && r.Url.Contains("api/vaults/70/agent-signing-key"), 1, "the generation request");

        var sent = _handler.RequestDetails.Single(r => r.Url.Contains("agent-signing-key"));
        Assert.Contains("\"replaceExisting\":false", sent.Body, StringComparison.Ordinal);
    }

    /// <summary>A vault that holds the private key sends nothing until the user has confirmed the replacement.</summary>
    [Fact]
    public async Task VaultHoldingTheKey_SendsNothing_UntilTheReplacementIsConfirmed()
    {
        var cut = RenderVault(71, AgentSigningVaultKeys.PrivateKey, AgentSigningVaultKeys.PublicKey);

        var pending = Invoke(cut);
        await Task.Yield();

        Assert.False(pending.IsCompleted, "the confirmation dialog is waiting for an answer");
        Assert.DoesNotContain(_handler.RequestsSnapshot(), r => r.Url.Contains("agent-signing-key"));
    }

    /// <summary>Replacing a key needs the permission to reveal secret values (the server refuses a writer without it): the UI
    /// offers no confirmation and sends nothing to a user who cannot reveal, while a first generation stays open to a writer.</summary>
    [Fact]
    public async Task VaultHoldingTheKey_WithoutTheRevealPermission_OffersNoReplacement_AndSendsNothing()
    {
        var cut = RenderVault(73, AgentSigningVaultKeys.PrivateKey, AgentSigningVaultKeys.PublicKey);
        var permissions = Services.GetRequiredService<PermissionService>();
        permissions.SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Vault, ResourceId = null, Permission = Permission.Write }],
            isAdmin: false, keys: []);

        await Invoke(cut);

        Assert.DoesNotContain(_handler.RequestsSnapshot(), r => r.Url.Contains("agent-signing-key"));
    }

    [Fact]
    public async Task VaultWithoutAKey_WithoutTheRevealPermission_StillGenerates()
    {
        _handler.SetJsonResponse("api/vaults/74/agent-signing-key", new AgentSigningKeyDto { PublicEntryJson = "{}", KeyId = new string('a', 32) });
        var cut = RenderVault(74, "OTHER_SECRET");
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Vault, ResourceId = null, Permission = Permission.Write }],
            isAdmin: false, keys: []);

        _ = Invoke(cut);
        await _handler.WhenRequestedAsync(r => r.Method == "POST" && r.Url.Contains("api/vaults/74/agent-signing-key"), 1, "the generation request");
    }

    [Fact]
    public async Task ServerRefusal_ShowsNoDialog_AndLeavesTheVaultAsItWas()
    {
        _handler.SetResponse("api/vaults/72/agent-signing-key", System.Net.HttpStatusCode.Conflict);
        var cut = RenderVault(72, "OTHER_SECRET");

        await Invoke(cut);

        Assert.Contains(_handler.RequestsSnapshot(), r => r.Method == "POST" && r.Url.Contains("agent-signing-key"));
    }
}
