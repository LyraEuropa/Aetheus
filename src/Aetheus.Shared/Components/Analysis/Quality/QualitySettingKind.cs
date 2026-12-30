// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>What the value of a quality setting is.</summary>
public enum QualitySettingKind
{
    /// <summary>A number from 0 to 100, decimals accepted.</summary>
    Percentage = 0,
    /// <summary>A whole number.</summary>
    Count = 1,
    /// <summary>A grade, from A to F.</summary>
    Grade = 2,
    /// <summary>True or false.</summary>
    Switch = 3,
    /// <summary>A list of path patterns. The whole list is one value.</summary>
    PatternList = 4
}
