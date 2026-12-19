// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Aetheus.Back.Middleware;

/// <summary>
/// The reason of an automatic HTTP 400 (invalid model state), handed to <see cref="RequestErrorLoggingMiddleware"/> so
/// the request's own log line says why it was refused. O-18: on 2026-12-04 the production log held 5792 bare
/// "HTTP 400 for POST /api/logs/batch" lines and no reason on them. Only field names and validation messages are
/// written, never a submitted value: the request body may carry secrets or a whole build log. A model-binding failure,
/// whose default message quotes the value, is written as its field name and <see cref="InvalidValue"/>.
/// </summary>
internal static class ModelValidationRefusal
{
    /// <summary>Most invalid fields named in one reason; the rest are counted.</summary>
    internal const int MaxFieldsNamed = 3;

    public static void Configure(ApiBehaviorOptions options)
    {
        var defaultFactory = options.InvalidModelStateResponseFactory;
        options.InvalidModelStateResponseFactory = context =>
        {
            context.HttpContext.Items[ErrorHandlingMiddleware.ErrorReasonItem] = Describe(context.ModelState);
            return defaultFactory(context);
        };
    }

    /// <summary>"validation failed: [12].Message: The field Message must be a string with a maximum length of 50000."
    /// for the first <see cref="MaxFieldsNamed"/> invalid fields, then how many more.</summary>
    internal static string Describe(ModelStateDictionary modelState)
    {
        var invalid = modelState
            .Where(entry => entry.Value is { Errors.Count: > 0 })
            .Select(entry => $"{(entry.Key.Length == 0 ? "body" : entry.Key)}: {string.Join("; ", entry.Value!.Errors.Select(error => Message(error, entry.Value.AttemptedValue)))}")
            .ToList();
        var named = string.Join(" | ", invalid.Take(MaxFieldsNamed));
        return invalid.Count > MaxFieldsNamed
            ? $"validation failed: {named} | and {invalid.Count - MaxFieldsNamed} more invalid field(s)"
            : $"validation failed: {named}";
    }

    /// <summary>Written instead of a model-binding message, whose default text quotes the client's value.</summary>
    internal const string InvalidValue = "invalid value";

    // A binding failure carries its exception, not a message: its type says enough without the payload. A binding
    // failure's message ("The value 'x' is not valid for Id.") quotes what the client sent: only "invalid value" is kept.
    private static string Message(ModelError error, string? attemptedValue)
    {
        if (IsBindingMessage(error.ErrorMessage, attemptedValue)) return InvalidValue;
        return error.ErrorMessage.Length > 0 ? error.ErrorMessage : error.Exception?.GetType().Name ?? "invalid";
    }

    private static bool IsBindingMessage(string message, string? attemptedValue) =>
        (!string.IsNullOrEmpty(attemptedValue) && message.Contains(attemptedValue, StringComparison.Ordinal))
        // The default binding messages (ModelBindingMessageProvider) that quote the value all start so.
        || message.StartsWith("The value '", StringComparison.Ordinal);
}
