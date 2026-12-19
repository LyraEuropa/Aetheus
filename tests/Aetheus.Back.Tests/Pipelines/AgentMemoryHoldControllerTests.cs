// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// An agent reports its own memory hold only: the ServerId claim of its token must name the server it reports
/// for, otherwise nothing is written on the runs.
/// </summary>
public sealed class AgentMemoryHoldControllerTests
{
    private readonly IAgentMemoryWaitRecorder _recorder = Substitute.For<IAgentMemoryWaitRecorder>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AgentMemoryHoldController Controller(string? serverIdClaim)
    {
        var claims = serverIdClaim is null ? Array.Empty<Claim>() : [new Claim("ServerId", serverIdClaim)];
        return new AgentMemoryHoldController(
            new AgentMemoryHoldService(_recorder, NullLogger<AgentMemoryHoldService>.Instance))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "agent")) }
            }
        };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("8")]
    [InlineData("not-a-number")]
    public async Task Report_ForAnotherServer_IsForbiddenAndWritesNothing(string? claim)
    {
        var result = await Controller(claim).Report(7, new AgentMemoryHoldRequest { Holding = true, AvailableMiB = 900, ThresholdMiB = 2457 }, Ct);

        Assert.IsType<ForbidResult>(result);
        await _recorder.DidNotReceiveWithAnyArgs().RecordHoldAsync(default, default, Arg.Any<CancellationToken>());
        await _recorder.DidNotReceiveWithAnyArgs().EndHoldAsync(default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Report_OwnHoldThenItsEnd_RecordsThenClearsTheWait()
    {
        var controller = Controller(7.ToString(CultureInfo.InvariantCulture));

        Assert.IsType<OkResult>(await controller.Report(7, new AgentMemoryHoldRequest { Holding = true, AvailableMiB = 900, ThresholdMiB = 2457 }, Ct));
        Assert.IsType<OkResult>(await controller.Report(7, new AgentMemoryHoldRequest { Holding = false, AvailableMiB = 6000, ThresholdMiB = 2457 }, Ct));

        await _recorder.Received(1).RecordHoldAsync(7, 2457, Arg.Any<CancellationToken>());
        await _recorder.Received(1).EndHoldAsync(7, Arg.Any<CancellationToken>());
    }
}
