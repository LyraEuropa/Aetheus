// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Extensions;
using Aetheus.Agent.Core.Workers;
using Aetheus.Agent.Linux;

// CLI mode: one-shot probe used by the installer right after writing
// appsettings.json. Runs the same .NET HTTP stack the agent will use, so
// TLS / DNS / proxy issues invisible to curl surface here instead of inside
// a 2-minute systemd start-timeout. Exit code feeds the installer.
var builder = Host.CreateApplicationBuilder(args);
var probeExitCode = await AgentBackendProbeEntrypoint.TryRunAsync(args, builder.Configuration).ConfigureAwait(false);
if (probeExitCode.HasValue)
    return probeExitCode.Value;

// Register shared agent services (config, enrollment, polling, heartbeat, docker)
builder.Services.AddAgentCore(builder.Configuration);

// Linux-specific implementations
builder.Services.AddLinuxAgentPlatform();

// systemd support
builder.Services.AddSystemd();

var host = builder.Build();
host.Run();
return 0;
