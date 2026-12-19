// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// Keeps MVC from reading the form of the request on its own. Any bound parameter (a <c>CancellationToken</c>
/// included) makes MVC build its value providers, and the form one reads the whole multipart body, up to 128 MB,
/// into memory or a temporary file before the action starts: the body would be consumed before
/// <see cref="BugReportUploadReader"/> reads it part by part, and every size bound would apply after the fact.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var factories = context.ValueProviderFactories;
        factories.RemoveType<FormValueProviderFactory>();
        factories.RemoveType<FormFileValueProviderFactory>();
        factories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
