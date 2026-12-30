// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Front.Layout;
using Aetheus.Shared.Components.Organizations;
using Aetheus.Shared.Components.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;

namespace Aetheus.Front.Tests.Services;

/// <summary>
/// ORG25-1: one choice, carried by the transport. Every API request and every realtime connection names the organization
/// chosen, so no page has to; a page added tomorrow follows it without a line.
/// </summary>
public sealed class OrganizationChoiceTransportTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public OrganizationChoiceTransportTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: true);
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto>());
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheApiClient_SendsTheOrganizationChosen_AndNothingForAll()
    {
        var active = Services.GetRequiredService<ActiveOrganizationService>();
        var sent = new List<string?>();
        using var http = new HttpClient(new OrganizationChoiceHandler(Services.GetRequiredService<OrganizationChoice>())
        {
            InnerHandler = new RecordingHandler(request =>
            {
                sent.Add(request.Headers.TryGetValues(OrganizationSelectionContract.HeaderName, out var values) ? string.Join(',', values) : null);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        });
        await active.RefreshAsync(Ct);

        await http.GetAsync(new Uri("https://api.test/api/projects"), Ct);
        await active.SetActiveAsync(8);
        await http.GetAsync(new Uri("https://api.test/api/projects"), Ct);
        await active.SetActiveAsync(ActiveOrganizationService.AllOrganizationsId);
        await http.GetAsync(new Uri("https://api.test/api/projects"), Ct);

        Assert.Equal([null, "8", null], sent);
    }

    [Fact]
    public async Task ARefusedChoice_IsReportedOnce_AndAnotherRefusalIsNot()
    {
        var choice = new OrganizationChoice();
        choice.Set(8);
        var refused = 0;
        choice.Refused += () => refused++;
        var code = "SomethingElse";
        using var http = new HttpClient(new OrganizationChoiceHandler(choice)
        {
            InnerHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new ApiError { Message = "refused", Code = code })
            })
        });

        await http.GetAsync(new Uri("https://api.test/api/projects"), Ct);
        Assert.Equal(0, refused);
        code = OrganizationErrorCodes.SelectionRefused;
        using var response = await http.GetAsync(new Uri("https://api.test/api/projects"), Ct);

        Assert.Equal(1, refused);
        // The caller still reads the refusal.
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ApiError>(Ct))!.Code);
    }

    [Fact]
    public void ARealtimeConnection_NamesTheOrganizationChosen()
    {
        var choice = new OrganizationChoice();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ApiBaseUrl"] = "https://api.test" }).Build();
        var factory = new HubConnectionFactory(config, Services.GetRequiredService<AuthStateProvider>(),
            NullLogger<AuthDelegatingHandler>.Instance, organizationChoice: choice);

        Assert.Equal("https://api.test/hubs/servers", factory.HubAddress("servers"));
        choice.Set(8);
        Assert.Equal($"https://api.test/hubs/servers?{OrganizationSelectionContract.HubQueryName}=8", factory.HubAddress("servers"));
    }

    /// <summary>The guard of the site: the client every page reads the API through, as the application registers it, carries
    /// the choice to the network.</summary>
    [Fact]
    public async Task TheSitesApiClient_CarriesTheChoiceToTheNetwork()
    {
        var sent = new List<string?>();
        var services = new ServiceCollection();
        FrontHostSetup.ConfigureServices(services, new ConfigurationBuilder().Build(), new HostEnvironment(), new LoggingBuilder(services));
        services.AddSingleton(Substitute.For<IJSRuntime>());
        services.AddSingleton(Services.GetRequiredService<NavigationManager>());
        services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder =>
            builder.PrimaryHandler = new RecordingHandler(request =>
            {
                sent.Add(request.Headers.TryGetValues(OrganizationSelectionContract.HeaderName, out var values) ? string.Join(',', values) : null);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })));
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<OrganizationChoice>().Set(8);
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ApiClient));

        await http.GetAsync(new Uri("api/projects", UriKind.Relative), Ct);

        Assert.Equal(["8"], sent);
    }

    private sealed class HostEnvironment : IWebAssemblyHostEnvironment
    {
        public string Environment => "Production";
        public string BaseAddress => "https://site.test/";
    }

    private sealed class LoggingBuilder(IServiceCollection services) : ILoggingBuilder
    {
        public IServiceCollection Services => services;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
