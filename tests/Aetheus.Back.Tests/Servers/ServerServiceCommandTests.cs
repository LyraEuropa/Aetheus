// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Exceptions;

namespace Aetheus.Back.Tests.Servers;

/// <summary>The command line queued for a service action, per service type: the executor that will
/// run it matters as much as the text, and a type the manager does not know is refused.</summary>
public sealed class ServerServiceCommandTests
{
    [Theory]
    [InlineData(ServiceAction.Start, "systemctl start nginx")]
    [InlineData(ServiceAction.Stop, "systemctl stop nginx")]
    [InlineData(ServiceAction.Restart, "systemctl restart nginx")]
    public void Systemd_UsesSystemctlThroughTheShellExecutor(ServiceAction action, string expected)
    {
        var (command, executor) = ServerServiceManager.BuildServiceCommand(action, "nginx", ServiceType.Systemd);

        Assert.Equal(expected, command);
        Assert.Equal(ExecutorType.Shell, executor);
    }

    // Audit AC-2: a container action is the Docker page's typed operation, never a `docker <verb> <name>` line for the
    // docker-exec executor, which read it as "exec into a container named docker".
    [Theory]
    [InlineData(ServiceAction.Start, OperationKind.DockerStartContainer)]
    [InlineData(ServiceAction.Stop, OperationKind.DockerStopContainer)]
    [InlineData(ServiceAction.Restart, OperationKind.DockerRestartContainer)]
    public void Docker_UsesTheTypedContainerOperation(ServiceAction action, OperationKind expected)
    {
        Assert.Equal(expected, ServerServiceManager.DockerContainerOperation(action));
        Assert.Throws<BadRequestException>(() => ServerServiceManager.BuildServiceCommand(action, "web", ServiceType.Docker));
    }

    [Theory]
    [InlineData(ServiceAction.Start, "net start \"Spooler\"")]
    [InlineData(ServiceAction.Stop, "net stop \"Spooler\"")]
    [InlineData(ServiceAction.Restart, "net stop \"Spooler\" && net start \"Spooler\"")]
    public void WindowsService_QuotesTheNameAndRestartsAsStopThenStart(ServiceAction action, string expected)
    {
        var (command, executor) = ServerServiceManager.BuildServiceCommand(action, "Spooler", ServiceType.WindowsService);

        Assert.Equal(expected, command);
        Assert.Equal(ExecutorType.Shell, executor);
    }

    [Fact]
    public void UnknownServiceType_IsRefused()
    {
        var exception = Assert.Throws<BadRequestException>(() =>
            ServerServiceManager.BuildServiceCommand(ServiceAction.Start, "x", (ServiceType)99));

        Assert.Contains("Unsupported service type", exception.Message, StringComparison.Ordinal);
    }
}
