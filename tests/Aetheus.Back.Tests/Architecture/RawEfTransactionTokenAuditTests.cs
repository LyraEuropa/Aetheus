// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// D18-COMMIT-TOKEN: a repository that owns a raw EF transaction (opened by <c>Database.BeginTransactionAsync</c> or
/// <c>ServerTaskNumbering.BeginAsync</c>) commits through <c>CommitUncancellableAsync(ct)</c> and rolls back through
/// <c>RollbackUncancellableAsync()</c> (<c>DbContextTransactionExtensions</c>), never through a cancellable
/// <c>CommitAsync(ct)</c> / <c>RollbackAsync(ct)</c>. A COMMIT or ROLLBACK cancelled by the token that aborted the work (the
/// host shutdown) makes Entity Framework log Transaction[20205] at Error and leaves the outcome ambiguous. The behaviour is
/// proved against PostgreSQL by <c>RawTransactionCancellationIntegrationTests</c>; this guard keeps every site on the helper.
/// </summary>
public class RawEfTransactionTokenAuditTests
{
    private static readonly Regex OwnsRawTransaction = new(
        @"Database\s*\.\s*BeginTransactionAsync\s*\(|ServerTaskNumbering\s*\.\s*BeginAsync\s*\(",
        RegexOptions.Compiled);

    // A commit or rollback with an argument; an empty argument list is the non-cancellable default.
    private static readonly Regex CancellableCall = new(
        @"\.\s*(CommitAsync|RollbackAsync)\s*\(\s*(?!CancellationToken\s*\.\s*None\b)[^\s)]",
        RegexOptions.Compiled);

    [Fact]
    public void Raw_EfTransaction_Sites_Never_Commit_Or_Rollback_With_A_Cancellable_Token()
    {
        var root = Path.Combine(RepositoryScan.Root, "src");
        var violations = new List<string>();

        foreach (var file in RepositoryScan.Enumerate(root, "*.cs"))
        {
            violations.AddRange(FindViolations(File.ReadAllText(file)).Select(
                line => $"{Path.GetRelativePath(root, file)}:{line}"));
        }

        Assert.True(violations.Count == 0,
            "Use transaction.CommitUncancellableAsync(ct) / transaction.RollbackUncancellableAsync() "
            + "(Services/DbContextTransactionExtensions.cs) on a raw EF transaction:\n  "
            + string.Join("\n  ", violations));
    }

    [Fact]
    public void The_Guard_Flags_A_Cancellable_Commit_And_Rollback_And_Accepts_The_Helpers()
    {
        const string owner = "await using var transaction = await db.Database.BeginTransactionAsync(ct);\n";

        Assert.Equal([2], FindViolations(owner + "await transaction.CommitAsync(ct);"));
        Assert.Equal([2], FindViolations(owner + "await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);"));
        Assert.Empty(FindViolations(owner + "await transaction.CommitUncancellableAsync(ct);"));
        Assert.Empty(FindViolations(owner + "await transaction.RollbackUncancellableAsync();"));
        Assert.Empty(FindViolations(owner + "await transaction.CommitAsync();"));
        Assert.Empty(FindViolations(owner + "await transaction.CommitAsync(CancellationToken.None);"));
        Assert.Empty(FindViolations("await scope.CommitAsync(ct);"));
    }

    private static List<int> FindViolations(string source)
    {
        var lines = new List<int>();
        if (!OwnsRawTransaction.IsMatch(source)) return lines;

        var split = source.Split('\n');
        for (var index = 0; index < split.Length; index++)
        {
            var code = split[index].TrimStart();
            if (code.StartsWith("//", StringComparison.Ordinal)) continue;
            if (CancellableCall.IsMatch(code)) lines.Add(index + 1);
        }

        return lines;
    }
}
