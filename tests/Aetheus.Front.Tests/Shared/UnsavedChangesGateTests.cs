// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>ORG25-2: changing organization starts the pages again; a form with unsaved changes is asked about first.</summary>
public sealed class UnsavedChangesGateTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly ImmediateDialogService _dialog;
    private readonly ActiveOrganizationService _orgs;

    public UnsavedChangesGateTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: true);
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto>());
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
        var overlay = new LyraOverlayService();
        _dialog = new ImmediateDialogService(new AppDialogs(overlay, new BunitTestHelper.StubLocalizer()), overlay);
        Services.AddSingleton<LyraDialogService>(_dialog);
        _orgs = new ActiveOrganizationService(Services.GetRequiredService<ApiClient>(), new InMemoryUserPreferences(),
            Services.GetRequiredService<AuthStateProvider>(), unsaved: Services.GetRequiredService<UnsavedChangesGate>());
    }

    private sealed class Model
    {
        [System.ComponentModel.DataAnnotations.Required] public string? Name { get; set; }
    }

    private async Task<(IRenderedComponent<EditForm> Form, EditContext Context)> OpenFormAsync()
    {
        await _orgs.RefreshAsync(Xunit.TestContext.Current.CancellationToken);
        var context = new EditContext(new Model());
        var form = Render<EditForm>(parameters => parameters
            .Add(component => component.EditContext, context)
            .Add(component => component.OnValidSubmit, () => { })
            .Add(component => component.ChildContent, (RenderFragment<EditContext>)(_ => builder =>
            {
                builder.OpenComponent<DataAnnotationsValidator>(0);
                builder.CloseComponent();
                builder.OpenComponent<UnsavedFormSignal>(1);
                builder.CloseComponent();
            })));
        return (form, context);
    }

    private static void Type(EditContext context, string? name)
    {
        ((Model)context.Model).Name = name;
        context.NotifyFieldChanged(context.Field(nameof(Model.Name)));
    }

    [Fact]
    public async Task AnUntouchedForm_AsksNothing()
    {
        await OpenFormAsync();

        await _orgs.SetActiveAsync(8);

        Assert.Equal(8, _orgs.Active!.Id);
        Assert.Equal(0, _dialog.OpenCount);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(null, null)]
    [InlineData(true, 8)]
    public async Task AChangedForm_IsAskedAbout_AndTheOrganizationFollowsTheAnswer(bool? answer, int? chosen)
    {
        var (_, context) = await OpenFormAsync();
        Type(context, "zz");
        _dialog.ConfirmResult = answer;

        await _orgs.SetActiveAsync(8);

        Assert.Equal(1, _dialog.OpenCount);
        Assert.Equal(chosen, _orgs.Active?.Id);
    }

    [Fact]
    public async Task ASubmittedForm_IsSaved_AndOneRefusedByItsRulesIsNot()
    {
        var (form, context) = await OpenFormAsync();
        var gate = Services.GetRequiredService<UnsavedChangesGate>();

        Type(context, string.Empty);
        await form.Find("form").SubmitAsync();
        Assert.True(gate.HasUnsavedChanges);

        Type(context, "zz");
        Assert.True(gate.HasUnsavedChanges);
        await form.Find("form").SubmitAsync();
        Assert.False(gate.HasUnsavedChanges);

        Type(context, "zz2");
        Assert.True(gate.HasUnsavedChanges);
    }

    [Fact]
    public async Task AFormLeft_IsNotAskedAboutAnyMore()
    {
        var (_, context) = await OpenFormAsync();
        Type(context, "zz");

        await DisposeComponentsAsync();

        Assert.False(Services.GetRequiredService<UnsavedChangesGate>().HasUnsavedChanges);
    }

    [Fact]
    public void ADraftOutsideAForm_SaysItselfWhenItIsUnsaved()
    {
        var dirty = false;
        Render<UnsavedFormSignal>(parameters => parameters.Add(signal => signal.IsDirty, () => dirty));
        var gate = Services.GetRequiredService<UnsavedChangesGate>();
        Assert.False(gate.HasUnsavedChanges);

        dirty = true;

        Assert.True(gate.HasUnsavedChanges);
    }
}
