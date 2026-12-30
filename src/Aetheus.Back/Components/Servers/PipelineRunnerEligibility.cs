// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Servers;

/// <summary>What one heartbeat says about the server's ability to run pipeline steps.</summary>
internal enum PipelineRunnerEligibility
{
    /// <summary>The beat cannot tell yet: the agent's runner probe has not completed (it reports null).</summary>
    Unknown,

    /// <summary>The beat positively reports the runner usable: probe true, supported protocol, <c>pipeline.build</c>.</summary>
    Eligible,

    /// <summary>The beat positively reports the runner unusable: probe false, missing or unsupported protocol,
    /// or no <c>pipeline.build</c> capability.</summary>
    Ineligible
}
