// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>One refused value: the setting, and what is expected instead. <see cref="Code"/> and
/// <see cref="Parameters"/> are for the reader that says it in the user's language, <see cref="Message"/> is the
/// English of an API client.</summary>
public sealed record QualitySettingError(
    string Key, string Code, IReadOnlyDictionary<string, string> Parameters, string Message)
{
    /// <summary>The key is no setting. <c>expected</c>: the names possible at that place, separated by commas.</summary>
    public const string UnknownKey = "QualitySettingUnknownKey";
    /// <summary>The value is not of the type of the setting. <c>kind</c>: a <see cref="QualitySettingKind"/>.</summary>
    public const string WrongType = "QualitySettingWrongType";
    /// <summary>The number is out of its bounds. <c>minimum</c>, <c>maximum</c>, <c>actual</c>.</summary>
    public const string OutOfBounds = "QualitySettingOutOfBounds";
    /// <summary>The value is better than the one of the grade above it. <c>other</c>: that setting's key,
    /// <c>otherValue</c>, <c>actual</c>, and <c>direction</c>: <c>atMost</c> or <c>atLeast</c>.</summary>
    public const string OutOfOrder = "QualitySettingOutOfOrder";
    /// <summary>The list is too long, or one of its patterns is empty or too long. <c>items</c>, <c>length</c>.</summary>
    public const string InvalidList = "QualitySettingInvalidList";

    /// <summary>The same refusal in the shape the API answers it.</summary>
    public ProblemDto ToProblem() => new(Code, new Dictionary<string, string>(Parameters) { ["key"] = Key });
}
