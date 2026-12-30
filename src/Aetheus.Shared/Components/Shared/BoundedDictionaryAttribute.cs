// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Aetheus.Shared.Components.Shared;

/// <summary>
/// Hardening (#25): bounds a Dictionary&lt;string,string&gt; (e.g. EnvironmentVariables) or
/// Dictionary&lt;string,JsonElement&gt; so a caller cannot DoS the API with megabytes of K/V pairs. Caps the
/// entry count and the length of each key and value (of its JSON text for a JsonElement).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class BoundedDictionaryAttribute(int maxEntries, int maxKeyLength, int maxValueLength) : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        IEnumerable<(string Key, int Length)> entries;
        int count;
        switch (value)
        {
            case IDictionary<string, string> texts:
                (count, entries) = (texts.Count, texts.Select(entry => (entry.Key, entry.Value?.Length ?? 0)));
                break;
            case IDictionary<string, JsonElement> elements:
                (count, entries) = (elements.Count, elements.Select(entry => (entry.Key,
                    entry.Value.ValueKind == JsonValueKind.Undefined ? 0 : entry.Value.GetRawText().Length)));
                break;
            default:
                return ValidationResult.Success;
        }

        if (count > maxEntries)
            return new ValidationResult(
                $"At most {maxEntries} entries are allowed.",
                [validationContext.MemberName!]);

        foreach (var (k, length) in entries)
        {
            if (k.Length > maxKeyLength)
                return new ValidationResult(
                    $"Key '{k}' exceeds maximum length of {maxKeyLength}.",
                    [validationContext.MemberName!]);
            if (length > maxValueLength)
                return new ValidationResult(
                    $"Value for key '{k}' exceeds maximum length of {maxValueLength}.",
                    [validationContext.MemberName!]);
        }

        return ValidationResult.Success;
    }
}
