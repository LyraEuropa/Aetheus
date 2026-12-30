// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>One quality setting: its key, what its value is, the bounds of a number and Aetheus's own value.</summary>
public sealed record QualitySettingDefinition(
    string Key, QualitySettingKind Kind, JsonElement AetheusValue, double Minimum = 0, double Maximum = 0);
