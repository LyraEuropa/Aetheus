// SPDX-License-Identifier: EUPL-1.2
using System.Xml.Linq;

namespace Aetheus.Back.Components.Inventory;

/// <summary>
/// R14-2 eighth verification follow-up (r14c): MSBuild matches item types (<c>&lt;projectreference&gt;</c>), metadata, properties and
/// task names (<c>&lt;msbuild&gt;</c>) whatever their case, but its reserved elements and attributes (<c>Import</c>, <c>Sdk</c>,
/// <c>Condition</c>, <c>Include</c>...) only in their exact case (verified on SDK 11: MSB4067, MSB4066, MSB4232). The inventory matches
/// every name whatever its case, on purpose: broader than MSBuild, and safe, since it only adds checks where MSBuild would fail.
/// </summary>
internal static class MsBuildXml
{
    /// <summary>Whether <paramref name="element"/> is the MSBuild element <paramref name="name"/>, whatever its case.</summary>
    public static bool Is(XElement element, string name) => string.Equals(element.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The MSBuild attribute <paramref name="name"/> of <paramref name="element"/>, whatever its case; null when absent.</summary>
    public static XAttribute? Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The MSBuild child element <paramref name="name"/> of <paramref name="element"/>, whatever its case; null when absent.</summary>
    public static XElement? Child(XElement element, string name) => element.Elements().FirstOrDefault(child => Is(child, name));
}
