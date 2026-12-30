// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications.MailTemplates;

namespace Aetheus.Back.Tests.MailTemplates;

/// <summary>
/// The template bodies saved before the component library was renamed hold its former class names, which its
/// renderer and editor no longer know: a saved alignment or size must survive the rename.
/// </summary>
public sealed class MailTemplateClassNamesTests
{
    [Theory]
    [InlineData("<p class=\"omni-align-center\">a</p>", "<p class=\"lyra-align-center\">a</p>")]
    [InlineData("<p class='omni-font-size-small omni-align-end'>a</p>", "<p class='lyra-font-size-small lyra-align-end'>a</p>")]
    [InlineData("<p class=\"own lyra-align-left\">a</p>", "<p class=\"own lyra-align-left\">a</p>")]
    [InlineData("<p class=\"x-omni-align-left\">omni-align-left</p>", "<p class=\"x-omni-align-left\">omni-align-left</p>")]
    [InlineData("<p title=\"omni-font-size-small\">a</p>", "<p title=\"omni-font-size-small\">a</p>")]
    public void Current_RenamesTheFormerClasses_AndNothingElse(string stored, string expected) =>
        Assert.Equal(expected, MailTemplateClassNames.Current(stored));

    [Fact]
    public void ASavedBodyWithTheFormerClasses_IsRenderedWithItsAlignmentAndSize()
    {
        var former = MailTemplateRenderer.Render("Subject", "<p class=\"omni-align-center omni-font-size-small\">Hello</p>",
            new MailTemplateData(new Dictionary<string, string?>(), new Dictionary<string, string?>()), MailRecipientStyle.Default);

        Assert.Matches("text-align: ?center", former.Html);
        Assert.Matches("font-size: ?14px", former.Html);
        Assert.DoesNotContain("omni-", former.Html, StringComparison.Ordinal);
    }
}
