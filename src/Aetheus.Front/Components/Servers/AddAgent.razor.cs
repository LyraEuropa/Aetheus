// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers;

public partial class AddAgent : IAsyncDisposable
{
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private ActiveOrganizationService Organizations { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private IConfiguration Config { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private ILogger<AddAgent> Logger { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;

    private WizardDialog _wizard = default!;
    private List<WizardStep> _steps = [];
    private int _currentStep;

    private string _platform = "linux";
    private int _tokenExpirationHours = 24;
    private RegistrationTokenDto? _generatedToken;
    private bool _tokenGenerating;
    // The organization chosen when the token was asked for.
    private int? _tokenOrganizationId;

    // ORG25-2: the organization the server will belong to; the registration token carries it.
    private int? _organizationId;
    private bool _organizationMissing;

    // Real-time Verify-step detection (SignalR + polling + registration-token fast-path + countdown)
    // lives in a collaborator so this page stays within the 600-line budget. See AgentDetectionMonitor.
    private AgentWizard.AgentDetectionMonitor? _detection;

    // Module selection - lifted from WizardInstallInstructions so the
    // capabilities step and the install step share the same state.
    // Defaults are intentionally all-on: the wizard pre-provisions a full-capability
    // managed server in one copy-paste (the common onboarding case). This is a UI
    // convenience only - the installer itself stays secure-by-default (a bare install
    // with no emitted flags grants zero privilege). Operators untick to harden.
    // See docs/contracts/deployment.md "Add-Agent wizard defaults" (owner decision 2026-06-21).
    private bool _includePipelineRunner = true;
    private bool _includeServerManagement = true;
    // Deployment agent (cross-agent deploy target) is opt-in OFF by default: most onboarded hosts are
    // CI/CD runners / managed servers, not deploy targets. Operators tick it for a deployment host.
    private bool _includeDeploymentAgent;
    // R3-57: patch-manage is ticked by default like the other capabilities (the operator unticks it).
    private bool _includePatchManagement = true;
    private bool _includeFirewallManagement;
    private bool _includeHostReboot;
    // D23-5 (owner decision 2026-12-23): ticked by default, so the server page's "Update" button works on a new agent.
    private bool _includeHostSystemUpdate = true;
    private bool _includeDocker = true;
    private bool _devModeInsecureTls;
    private bool _devModeAutoApplied;

    // Local dev reaches the backend over plain HTTP on :5300 (the HTTPS :5301 endpoint isn't used
    // by the tunnelled agent). Production overrides this via Aetheus:PublicApiBaseUrl, surfaced
    // through GetAgentServerUrlAsync.
    private const string DefaultApiBaseUrl = LocalDevelopmentEndpoints.ApiHttpBaseUrl;

    private string _serverBaseUrl = "";
    private string SiteVersion => (Config["App:Version"] ?? "dev").Trim();
    private string ServerBaseUrl => string.IsNullOrEmpty(_serverBaseUrl)
        ? (Config["ApiBaseUrl"] ?? DefaultApiBaseUrl).TrimEnd('/')
        : _serverBaseUrl;

    internal List<string> GetAllCommands()
    {
        if (_platform == "linux")
        {
            // F-002: the TLS-bypass fragments are emitted ONLY in dev mode (self-signed cert), matching
            // WizardInstallInstructions - outside dev mode the commands keep full TLS validation.
            return [.. AgentWizard.AgentInstallCommands.BuildLinux(ServerBaseUrl, _devModeInsecureTls, LinuxModuleFlags())];
        }
        return
        [
            $"Invoke-WebRequest -Uri {ServerBaseUrl}/downloads/aetheus-agent-win-x64.zip -OutFile $env:TEMP\\aetheus-agent-win.zip",
            "Expand-Archive -Path $env:TEMP\\aetheus-agent-win.zip -DestinationPath $env:TEMP\\AetheusAgentInstall -Force",
            $"powershell -ExecutionPolicy Bypass -File $env:TEMP\\AetheusAgentInstall\\install-agent-windows.ps1 -ServerUrl '{ServerBaseUrl}'{AgentWizard.AgentInstallFlags.BuildWindows(_includePipelineRunner)}"
        ];
    }

    // Shared with WizardInstallInstructions via AgentInstallFlags so the "copy all" summary matches the
    // command shown in the install step (S-TECH-WZFL).
    private string LinuxModuleFlags() => AgentWizard.AgentInstallFlags.BuildLinux(
        _includePipelineRunner, _includeServerManagement, _includeDeploymentAgent,
        _includePatchManagement, _includeFirewallManagement, _includeDocker, _includeHostReboot, _includeHostSystemUpdate);

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _serverBaseUrl = (await Api.Security.GetAgentServerUrlAsync()
                ?? (Config["ApiBaseUrl"] ?? DefaultApiBaseUrl)).TrimEnd('/');
        }
        catch (HttpRequestException)
        {
            _serverBaseUrl = (Config["ApiBaseUrl"] ?? DefaultApiBaseUrl).TrimEnd('/');
        }
        _detection = new AgentWizard.AgentDetectionMonitor(Api, HubFactory, Logger,
            () => InvokeAsync(OnDetectionChanged));
        _steps = BuildSteps();
        Breadcrumb.Set(
            new BreadcrumbItem(L["Servers"], "/servers"),
            new BreadcrumbItem(L["AddAgent"]));
    }

    private List<WizardStep> BuildSteps() =>
    [
        new WizardStep { Title = L["WizardStepPlatform"], Content = BuildPlatformStep() },
        new WizardStep { Title = L["WizardStepCapabilities"], Content = BuildCapabilitiesStep() },
        new WizardStep { Title = L["WizardStepInstall"], Content = BuildInstallStep() },
        new WizardStep { Title = L["WizardStepVerify"], Content = BuildVerifyStep() },
    ];

    private void RefreshSteps()
    {
        _steps = BuildSteps();
        StateHasChanged();
    }

    private bool CanAdvance() => _currentStep switch
    {
        0 => !string.IsNullOrEmpty(_platform) && !Organizations.MustBeNamed(_organizationId),
        _ => true,
    };

    // Block leaving the capabilities step (index 1) when the agent would have no actionable role:
    // neither the pipeline-runner module (CI/CD) nor server-management. The step shows an inline
    // warning; this dialog explains why Next is refused. Returns true to allow advancing.
    private async Task<bool> ValidateBeforeNextAsync(int currentStep)
    {
        if (currentStep == 1 && !_includePipelineRunner && !_includeServerManagement && !_includeDeploymentAgent && !_includePatchManagement && !_includeFirewallManagement && !_includeHostReboot && !_includeHostSystemUpdate)
        {
            await Dialog.Alert(L["WizardNoModuleError"], L["WizardNoModuleErrorTitle"], new LyraAlertOptions { OkButtonText = L["OK"] });
            return false;
        }
        return true;
    }

    // Docker container isolation is a pipeline feature - it requires the pipeline-runner module, so
    // force it off whenever the runner is unselected. Independent of server-management, which manages
    // the Docker service on its own (the operator may want server admin without container isolation).
    private void NormalizeDocker()
    {
        if (!_includePipelineRunner)
            _includeDocker = false;
    }

    private async Task OnStepChanged(int step)
    {
        var previousStep = _currentStep;
        _currentStep = step;

        // Step 1 = capabilities: auto-detect dev-mode TLS on first visit.
        if (step == 1 && !_devModeAutoApplied && IsLocalhostUrl(ServerBaseUrl))
        {
            _devModeInsecureTls = true;
            _devModeAutoApplied = true;
        }

        // The monitor watches the token on the install step and looks for the agent on the verify step.
        if (previousStep is 2 or 3 && _detection is not null)
            await _detection.StopAsync();
        if (step == 2)
            await ShowUsableTokenAsync();
        if (step == 3 && _detection is not null && !(previousStep == 2 && _detection.AgentFound))
            await _detection.StartAsync(_generatedToken);

        RefreshSteps();
    }

    /// <summary>INST-27: the install step never shows a token that is used, expired or made for another organization: it
    /// is replaced. The token shown is then watched, so that it leaves the screen as soon as it has served.</summary>
    private async Task ShowUsableTokenAsync()
    {
        if (_tokenGenerating) return;
        if (_generatedToken is { } shown)
        {
            _tokenGenerating = true;
            _generatedToken = null;
            RefreshSteps();
            var current = await ReadTokenAsync(shown.Id);
            _tokenGenerating = false;
            // Unreadable (deleted, refused): nothing says it still serves, so it is not shown again.
            if (current is { IsUsed: false, IsExpired: false } && _organizationId == _tokenOrganizationId)
                _generatedToken = shown;
        }

        // Another organization may be chosen while the server makes the token: that one is dropped and another is made.
        while (_generatedToken is null)
        {
            var requestedFor = _organizationId;
            await GenerateTokenAsync();
            if (_generatedToken is null) return;
            if (_organizationId != requestedFor) _generatedToken = null;
        }

        if (_currentStep == 2 && _detection is not null)
            await _detection.StartAsync(_generatedToken, limited: false);
    }

    private async Task<RegistrationTokenDto?> ReadTokenAsync(int id)
    {
        try
        {
            return await Api.Auth.GetRegistrationTokenAsync(id);
        }
        catch (HttpRequestException ex)
        {
            Logger.LogWarning(ex, "[AddAgent] The state of the registration token could not be read; a new one is made");
            return null;
        }
    }

    // The monitor waits for this call: what follows it (a step change, a new token) stops the monitor, so it must not be
    // awaited here.
    private void OnDetectionChanged()
    {
        RefreshSteps();
        if (_currentStep != 2 || _detection is null) return;
        if (_detection.AgentFound)
            _ = InvokeAsync(_wizard.NextStep);
        else if (_detection.TokenExpired && !_tokenGenerating)
            _ = InvokeAsync(RenewExpiredTokenAsync);
    }

    private async Task RenewExpiredTokenAsync()
    {
        await _detection!.StopAsync();
        await ShowUsableTokenAsync();
        RefreshSteps();
    }

    /// <summary>The page that sent the user here to add a server (the pipeline setup wizard's
    /// summary, with its choices). Done, Cancel and Back return to it when it is local.</summary>
    [SupplyParameterFromQuery(Name = LocalReturnUrl.Parameter)] public string? ReturnUrl { get; set; }

    private string ExitHref => LocalReturnUrl.Validated(ReturnUrl) ?? "/servers";

    private void GoBack() => Navigation.NavigateTo(ExitHref);

    private void OnFinish() => Navigation.NavigateTo(ExitHref);

    private static bool IsLocalhostUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    // --- Capabilities step ---
    private RenderFragment BuildCapabilitiesStep() => builder =>
    {
        builder.OpenComponent<AgentWizard.WizardCapabilitiesStep>(0);
        builder.AddAttribute(1, "Platform", _platform);
        builder.AddAttribute(2, "IncludePipelineRunner", _includePipelineRunner);
        builder.AddAttribute(3, "IncludePipelineRunnerChanged", EventCallback.Factory.Create<bool>(this, v => { _includePipelineRunner = v; NormalizeDocker(); RefreshSteps(); }));
        builder.AddAttribute(4, "IncludeServerManagement", _includeServerManagement);
        builder.AddAttribute(5, "IncludeServerManagementChanged", EventCallback.Factory.Create<bool>(this, v => { _includeServerManagement = v; RefreshSteps(); }));
        builder.AddAttribute(6, "IncludeDeploymentAgent", _includeDeploymentAgent);
        builder.AddAttribute(7, "IncludeDeploymentAgentChanged", EventCallback.Factory.Create<bool>(this, v => { _includeDeploymentAgent = v; RefreshSteps(); }));
        builder.AddAttribute(8, "IncludeDocker", _includeDocker);
        builder.AddAttribute(9, "IncludeDockerChanged", EventCallback.Factory.Create<bool>(this, v => { _includeDocker = v; RefreshSteps(); }));
        builder.AddAttribute(10, "DevModeInsecureTls", _devModeInsecureTls);
        builder.AddAttribute(11, "DevModeInsecureTlsChanged", EventCallback.Factory.Create<bool>(this, v => { _devModeInsecureTls = v; RefreshSteps(); }));
        builder.AddAttribute(12, "IncludePatchManagement", _includePatchManagement);
        builder.AddAttribute(13, "IncludePatchManagementChanged", EventCallback.Factory.Create<bool>(this, v => { _includePatchManagement = v; RefreshSteps(); }));
        builder.AddAttribute(14, "IncludeFirewallManagement", _includeFirewallManagement);
        builder.AddAttribute(15, "IncludeFirewallManagementChanged", EventCallback.Factory.Create<bool>(this, v => { _includeFirewallManagement = v; RefreshSteps(); }));
        builder.AddAttribute(16, "IncludeHostReboot", _includeHostReboot);
        builder.AddAttribute(17, "IncludeHostRebootChanged", EventCallback.Factory.Create<bool>(this, v => { _includeHostReboot = v; RefreshSteps(); }));
        builder.AddAttribute(18, "IncludeHostSystemUpdate", _includeHostSystemUpdate);
        builder.AddAttribute(19, "IncludeHostSystemUpdateChanged", EventCallback.Factory.Create<bool>(this, v => { _includeHostSystemUpdate = v; RefreshSteps(); }));
        builder.CloseComponent();
    };

    // --- Platform step ---
    private RenderFragment BuildPlatformStep() => builder =>
    {
        builder.OpenComponent<LyraStack>(0);
        builder.AddAttribute(1, nameof(LyraStack.Gap), LyraSpacing.Medium);
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<CreationOrganizationField>(10);
            inner.AddComponentParameter(11, nameof(CreationOrganizationField.Id), "add-agent-organization");
            inner.AddComponentParameter(15, nameof(CreationOrganizationField.ResourceType), ResourceType.Server);
            inner.AddComponentParameter(12, nameof(CreationOrganizationField.Value), _organizationId);
            inner.AddComponentParameter(13, nameof(CreationOrganizationField.ValueChanged), EventCallback.Factory.Create<int?>(this, ChooseOrganization));
            inner.AddComponentParameter(14, nameof(CreationOrganizationField.ShowRequired), _organizationMissing);
            inner.CloseComponent();

            inner.OpenElement(20, "p");
            inner.AddContent(21, L["WizardPlatformDescription"]);
            inner.CloseElement();

            // One choice among two LE selectable cards, in a named radio group; R-3: the two are tiles of
            // one LyraTileGrid (same width, same height).
            inner.OpenComponent<LyraTileGrid>(22);
            inner.AddAttribute(23, nameof(LyraTileGrid.Columns), 2);
            inner.AddAttribute(24, "role", "radiogroup");
            inner.AddAttribute(25, "aria-label", L["Platform"].Value);
            inner.AddAttribute(26, "ChildContent", (RenderFragment)(options =>
            {
                BuildPlatformOption(options, "linux", L["Linux"]);
                BuildPlatformOption(options, "windows", L["Windows"]);
            }));
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    /// <summary>A token already made carries the organization it was made for: another choice needs another token.</summary>
    private void ChooseOrganization(int? organizationId)
    {
        if (organizationId == _organizationId) return;
        _organizationId = organizationId;
        _organizationMissing = false;
        _generatedToken = null;
        RefreshSteps();
    }

    private void BuildPlatformOption(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder, string value, string label)
    {
        var isSelected = _platform == value;
        var seq = value == "linux" ? 10 : 20;

        async Task SelectAsync()
        {
            _platform = value;
            // Without its organization the server would have nowhere to go: the field says so, the wizard stays here.
            _organizationMissing = Organizations.MustBeNamed(_organizationId);
            RefreshSteps();
            if (_organizationMissing) return;
            await _wizard.NextStep();
        }

        // LE's LyraSelectableCard. Picking a card, even the chosen one again, moves on to the next
        // step; the choice shows by the accent frame and tint alone, no check mark.
        builder.OpenComponent<LyraSelectableCard>(seq);
        builder.AddComponentParameter(seq + 1, nameof(LyraSelectableCard.Title), label);
        builder.AddComponentParameter(seq + 2, nameof(LyraSelectableCard.Value), isSelected);
        builder.AddComponentParameter(seq + 3, nameof(LyraSelectableCard.ValueChanged), EventCallback.Factory.Create<bool>(this, _ => SelectAsync()));
        // Brand SVG icon (Tux silhouette for Linux, 4-pane logo for Windows), decorative.
        builder.AddComponentParameter(seq + 4, nameof(LyraSelectableCard.Icon), (RenderFragment)(icon =>
            icon.AddMarkupContent(0, value == "linux" ? LinuxBrandSvg : WindowsBrandSvg)));
        builder.CloseComponent();
    }

    // Simplified Tux silhouette (public-domain) - keeps the file dependency-free.
    private const string LinuxBrandSvg =
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" width=\"32\" height=\"32\" aria-hidden=\"true\" focusable=\"false\">"
        + "<path fill=\"currentColor\" d=\"M12 2c-2.4 0-3.8 1.9-3.8 4.6 0 1.4.4 2.6.4 3.5 0 1-.7 1.6-1.6 2.6-1.4 1.4-2.5 2.7-2.5 4.4 0 1.7 1 2.4 1 3.4 0 .8-.5 1-.5 1.4 0 .8 1.5 1.1 3.5 1.1.9 0 1.6-.2 1.9-.7.3-.4.6-.6 1.6-.6s1.3.2 1.6.6c.3.5 1 .7 1.9.7 2 0 3.5-.3 3.5-1.1 0-.4-.5-.6-.5-1.4 0-1 1-1.7 1-3.4 0-1.7-1.1-3-2.5-4.4-1-1-1.6-1.6-1.6-2.6 0-.9.4-2.1.4-3.5C15.8 3.9 14.4 2 12 2Zm-1.6 3.4c.5 0 .9.4.9.9s-.4.9-.9.9-.9-.4-.9-.9.4-.9.9-.9Zm3.2 0c.5 0 .9.4.9.9s-.4.9-.9.9-.9-.4-.9-.9.4-.9.9-.9ZM12 8c.7 0 1.4.4 1.4 1 0 .4-.7.7-1.4.7s-1.4-.3-1.4-.7c0-.6.7-1 1.4-1Z\"/>"
        + "</svg>";

    // Windows 4-pane brand glyph.
    private const string WindowsBrandSvg =
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" width=\"32\" height=\"32\" aria-hidden=\"true\" focusable=\"false\">"
        + "<path fill=\"currentColor\" d=\"M3 5.5 11 4.4v7.1H3V5.5Zm0 7.5h8v7.1L3 19V13Zm9-8.7L22 3v8.5H12V4.3Zm0 8.7h10v8.5l-10-1.3V13Z\"/>"
        + "</svg>";

    // --- Token step ---
    private static void BuildTokenComponent(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder, int seq, string token)
    {
        builder.OpenComponent<AgentWizard.WizardTokenBlock>(seq);
        builder.AddAttribute(seq + 1, "Token", token);
        builder.CloseComponent();
    }

    private async Task GenerateTokenAsync()
    {
        _tokenGenerating = true;
        RefreshSteps();

        _tokenOrganizationId = _organizationId;
        _generatedToken = await Api.Auth.CreateRegistrationTokenAsync(_tokenExpirationHours, organizationId: _organizationId);
        _tokenGenerating = false;

        if (_generatedToken is null)
            Toast.Error("Error", "WizardTokenFailed");
        else
            Toast.Success("Generated", "WizardTokenGenerated");

        RefreshSteps();
    }

    // --- Install step ---
    private RenderFragment BuildInstallStep() => builder =>
    {
        builder.OpenComponent<AgentWizard.WizardInstallStep>(0);
        builder.AddAttribute(1, "Platform", _platform);
        builder.AddAttribute(2, "ServerBaseUrl", ServerBaseUrl);
        builder.AddAttribute(3, "SiteVersion", SiteVersion);
        builder.AddAttribute(4, "InstallerToken", _generatedToken?.Token);
        builder.AddAttribute(5, "IncludePipelineRunner", _includePipelineRunner);
        builder.AddAttribute(6, "IncludeServerManagement", _includeServerManagement);
        builder.AddAttribute(7, "IncludeDeploymentAgent", _includeDeploymentAgent);
        builder.AddAttribute(8, "IncludeDocker", _includeDocker);
        builder.AddAttribute(9, "DevModeInsecureTls", _devModeInsecureTls);
        builder.AddAttribute(10, "IncludePatchManagement", _includePatchManagement);
        builder.AddAttribute(11, "IncludeFirewallManagement", _includeFirewallManagement);
        builder.AddAttribute(12, "IncludeHostReboot", _includeHostReboot);
        builder.AddAttribute(13, "IncludeHostSystemUpdate", _includeHostSystemUpdate);
        builder.CloseComponent();
    };

    // --- Verify step (delegates to AgentDetectionMonitor) ---
    private RenderFragment BuildVerifyStep() => builder =>
    {
        builder.OpenComponent<AgentWizard.WizardVerifyStep>(0);
        builder.AddAttribute(1, "AgentFound", _detection?.AgentFound ?? false);
        builder.AddAttribute(2, "Listening", _detection?.Listening ?? false);
        builder.AddAttribute(3, "AgentName", _detection?.AgentName);
        builder.AddAttribute(4, "HubError", _detection?.HubError);
        builder.AddAttribute(5, "OnStart", EventCallback.Factory.Create(this, StartDetectionAsync));
        builder.AddAttribute(6, "OnCancel", EventCallback.Factory.Create(this, CancelDetectionAsync));
        builder.AddAttribute(7, "ElapsedSeconds", _detection?.ElapsedSeconds ?? 0);
        builder.AddAttribute(8, "MaxSeconds", AgentWizard.AgentDetectionMonitor.MaxSeconds);
        builder.AddAttribute(9, "TimedOut", _detection?.TimedOut ?? false);
        builder.AddAttribute(10, "DetectedServerId", _detection?.DetectedServerId);
        builder.CloseComponent();
    };

    private Task StartDetectionAsync() => _detection?.StartAsync(_generatedToken) ?? Task.CompletedTask;

    private Task CancelDetectionAsync() => _detection?.CancelAsync() ?? Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_detection is not null)
            await _detection.DisposeAsync();
    }
}
