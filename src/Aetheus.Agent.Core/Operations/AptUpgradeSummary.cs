// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>apt-get's summary line, "12 upgraded, 1 newly installed, 0 to remove and 3 not upgraded." (the helper forces
/// the C locale so the words are these).</summary>
internal static partial class AptUpgradeSummary
{
    public static int? Count(string line)
    {
        var match = SummaryRegex().Match(line);
        return match.Success
            ? int.Parse(match.Groups["upgraded"].Value, CultureInfo.InvariantCulture)
                + int.Parse(match.Groups["installed"].Value, CultureInfo.InvariantCulture)
            : null;
    }

    [GeneratedRegex(@"^\s*(?<upgraded>\d{1,6}) upgraded, (?<installed>\d{1,6}) newly installed, \d{1,6} to remove and \d{1,6} not upgraded\.", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryRegex();
}
