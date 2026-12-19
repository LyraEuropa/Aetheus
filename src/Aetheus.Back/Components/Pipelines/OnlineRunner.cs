// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// An online runner read by id together with its O-36 maintenance state (<see cref="RunnerLoadOrdering.UpdatingSystem"/>),
/// in one statement (<see cref="IPipelineRunnerTargetReader.FindOnlineRunnerByIdAsync"/>): the dispatch that loads a
/// run's affinity runner knows whether it applies its system updates before a reboot without a second read. The state
/// is the one read with the server, for the pass that read it; it is never kept beyond that pass.
/// </summary>
public sealed record OnlineRunner(Server Server, bool UnderMaintenance);
