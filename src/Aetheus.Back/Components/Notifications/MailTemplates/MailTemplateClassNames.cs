// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Notifications.MailTemplates;

/// <summary>
/// The alignment and size classes of a mail template body carried the prefix of the library before it was renamed
/// from OmniEurope.Blazor to LyraEuropa.Blazor, and the bodies saved then still do. The editor and the renderer of
/// the library only know the new names, so a body is read through here; the stored row is not rewritten, which
/// leaves it as the previous release reads it until someone saves the template again.
/// </summary>
internal static partial class MailTemplateClassNames
{
    [GeneratedRegex("""(?<=\bclass\s*=\s*(?:"[^"<>]*|'[^'<>]*))(?<![\w-])omni-(?=(?:align|font-size)-)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex FormerClassPrefix();

    internal static string Current(string body) => FormerClassPrefix().Replace(body, "lyra-");
}
