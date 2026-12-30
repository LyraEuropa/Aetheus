// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Settings that go from the best to the worst and stay in that order: the limit of the A, then those of the grades
/// under it. Past the last one the grade is the next one, so a scale without the limit of the E never gives an F.</summary>
/// <param name="Keys">The keys, the limit of the A first.</param>
/// <param name="HigherIsBetter">True when a value under the limit is worse (the coverage).</param>
public sealed record QualityScaleDefinition(IReadOnlyList<string> Keys, bool HigherIsBetter)
{
    /// <summary>True when <paramref name="value"/> asks more than <paramref name="limit"/>.</summary>
    public bool IsStricter(double value, double limit) => HigherIsBetter ? value > limit : value < limit;
}
