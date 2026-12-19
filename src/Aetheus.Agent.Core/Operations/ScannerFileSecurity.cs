// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;

namespace Aetheus.Agent.Core.Operations;

internal static class ScannerFileSecurity
{
    /// <summary>Restricts a scanner path to its owner. A filesystem without Unix modes is still bounded by
    /// the agent service account, so the failure does not stop the scan; it is logged as a warning.</summary>
    internal static void TrySetOwnerOnly(string path, ILogger logger) =>
        OwnerOnlyDirectory.TrySet(path, (exception, failedPath) =>
            logger.LogWarning(exception, "Could not restrict scanner path {Path} to owner-only permissions", failedPath));
}
