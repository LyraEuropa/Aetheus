// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Extensions;
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Core.Workers;
using Aetheus.Agent.Windows.Collectors;
using Aetheus.Agent.Windows.Executors;
using Aetheus.Agent.Windows.Services;
using Microsoft.Extensions.Logging.EventLog;

// CLI mode: one-shot probe used by the installer right after writing
// appsettings.json (parity with Aetheus.Agent.Linux). Runs the same .NET
// HTTP stack the agent will use, so TLS / DNS / proxy issues surface here
// instead of inside a service start-timeout. Exit code feeds the installer.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
var probeExitCode = await AgentBackendProbeEntrypoint.TryRunAsync(args, builder.Configuration).ConfigureAwait(false);
if (probeExitCode.HasValue)
    return probeExitCode.Value;

// Register shared agent services (config, enrollment, polling, heartbeat, docker)
builder.Services.AddAgentCore(builder.Configuration);

// Windows-specific implementations
builder.Services.AddSingleton<ICredentialProtector, WindowsCredentialProtector>();
builder.Services.AddSingleton<WindowsMetricsCollector>();
builder.Services.AddSingleton<IMetricsCollector>(sp => sp.GetRequiredService<WindowsMetricsCollector>());
builder.Services.AddSingleton<IHostMemoryReader>(sp => sp.GetRequiredService<WindowsMetricsCollector>());
builder.Services.AddSingleton<IServiceCollector, WindowsServiceCollector>();
builder.Services.AddSingleton<IExecutor, WindowsShellExecutor>();
// PLAN-003 L51: the shell steps of a stage that demands shell.posix, run by Git for Windows' bash.
builder.Services.AddSingleton<IExecutor, GitBashShellExecutor>();
// ADR-065: once at start, the journal says whether the Docker engine answers this agent and, if not, what the PC needs.
builder.Services.AddHostedService<WindowsDockerPrerequisiteCheck>();

// Windows Service support
builder.Services.AddWindowsService();

// The Windows Event Log is this agent's journal, as journald is the Linux agent's (ADR-064): the source is
// named explicitly so the installer registers exactly this one and proves enrollment from its events. The
// host's default keeps the Event Log at Warning; appsettings.json lowers it to Information, so the lines
// the Linux installer reads from journald ("Enrolled successfully", "Initial heartbeat sent") are there too.
builder.Services.Configure<EventLogSettings>(settings => settings.SourceName = "Aetheus Agent");

var host = builder.Build();
host.Run();
return 0;
