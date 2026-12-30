// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// ORG25-2: changing organization starts the pages again, so every form of a page tells the shared gate when it holds
/// unsaved changes (<c>UnsavedFormSignal</c>). A form in a dialog does not need it: the organization cannot be changed
/// behind an open dialog. The sign-in pages have no organization to change.
/// </summary>
public sealed class UnsavedFormSignalGuardTests
{
    private static readonly HashSet<string> SignedOutPages = ["AccountSetup.razor", "ChangePasswordRequired.razor", "Login.razor", "SetPassword.razor"];

    private static readonly Regex Form = new(@"<(?:LyraTemplateForm|EditForm)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Signal = new(@"<UnsavedFormSignal\s*/>", RegexOptions.CultureInvariant);

    [Fact]
    public void EveryFormOfAPage_SaysWhenItHoldsUnsavedChanges()
    {
        var front = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");
        var forms = 0;
        var missing = new List<string>();
        foreach (var file in RepositoryScan.Enumerate(front, "*.razor"))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith("Dialog.razor", StringComparison.Ordinal) || SignedOutPages.Contains(name)) continue;
            var source = File.ReadAllText(file);
            var count = Form.Count(source);
            forms += count;
            if (Signal.Count(source) < count) missing.Add(Path.GetRelativePath(front, file));
        }

        Assert.True(forms >= 25, $"Expected the pages to hold many forms, found {forms}.");
        Assert.True(missing.Count == 0, "Put <UnsavedFormSignal /> in each form of these pages:\n  " + string.Join("\n  ", missing));
    }
}
