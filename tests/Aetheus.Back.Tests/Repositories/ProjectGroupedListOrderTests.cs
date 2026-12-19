// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Environments;
using Aetheus.Back.Components.Releases;
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Back.Components.Vaults;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.Tests.Repositories;

/// <summary>
/// O-11: a global list grouped by project asks its rows ordered by project first (the rows of no project
/// ahead, as the grid orders its empty group), the reader's sort applying inside each project, so every
/// page holds whole groups in a row. Without the grouping the order is the reader's sort alone.
/// </summary>
public sealed class ProjectGroupedListOrderTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly int _alpha;
    private readonly int _beta;

    public ProjectGroupedListOrderTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new AppDbContext(options);
        // Created in the reverse of their names' order, so an order by id cannot pass for an order by name.
        var beta = new Project { Name = "Beta" };
        var alpha = new Project { Name = "Alpha" };
        _db.Projects.AddRange(beta, alpha);
        _db.SaveChanges();
        _alpha = alpha.Id;
        _beta = beta.Id;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void GroupFirstBy_PutsTheGroupBeforeTheQueryOwnOrder()
    {
        var rows = new[] { (Group: "b", Name: "x"), (Group: "a", Name: "z"), (Group: "b", Name: "a"), (Group: "a", Name: "y") }
            .AsQueryable()
            .OrderByDescending(row => row.Name)
            .ThenBy(row => row.Group);

        var grouped = rows.GroupFirstBy(row => row.Group).ToList();

        Assert.Equal(["a:z", "a:y", "b:x", "b:a"], grouped.Select(row => $"{row.Group}:{row.Name}"));
    }

    [Fact]
    public void GroupFirstBy_RefusesAQueryWithoutOrder()
    {
        var rows = new[] { 1, 2 }.AsQueryable().Where(value => value > 0);

        Assert.Throws<InvalidOperationException>(() => rows.GroupFirstBy(value => value));
    }

    [Fact]
    public async Task VariableLibraries_GroupedByProject_KeepTheNameOrderInsideEachProject()
    {
        _db.VariableLibraries.AddRange(
            new VariableLibrary { Name = "b-two", Description = "d", ProjectId = _beta },
            new VariableLibrary { Name = "a-two", Description = "d", ProjectId = _alpha },
            new VariableLibrary { Name = "shared", Description = "d" },
            new VariableLibrary { Name = "a-one", Description = "d", ProjectId = _alpha },
            new VariableLibrary { Name = "b-one", Description = "d", ProjectId = _beta });
        await _db.SaveChangesAsync(Ct);
        var repo = new VariableLibraryRepository(_db);

        var (grouped, total) = await repo.GetLibrariesPagedAsync(null, null, null, null, 1, 10, ct: Ct, sortBy: "Name", groupByProject: true);
        var (plain, _) = await repo.GetLibrariesPagedAsync(null, null, null, null, 1, 10, ct: Ct, sortBy: "Name");

        Assert.Equal(5, total);
        Assert.Equal(["shared", "a-one", "a-two", "b-one", "b-two"], grouped.Select(library => library.Name));
        Assert.Equal(["a-one", "a-two", "b-one", "b-two", "shared"], plain.Select(library => library.Name));
    }

    [Fact]
    public async Task Vaults_GroupedByProject_PageHoldsWholeGroups()
    {
        _db.Vaults.AddRange(
            new Vault { Name = "b-one", Description = "d", ProjectId = _beta },
            new Vault { Name = "a-one", Description = "d", ProjectId = _alpha },
            new Vault { Name = "a-two", Description = "d", ProjectId = _alpha });
        await _db.SaveChangesAsync(Ct);
        var repo = new VaultRepository(_db, TimeProvider.System);

        // Sorted by name descending, the reader's order stays inside each project.
        var (firstPage, total) = await repo.GetVaultsPagedAsync(null, null, null, null, 1, 2, ct: Ct,
            sortBy: "Name", sortDescending: true, groupByProject: true);

        Assert.Equal(3, total);
        Assert.Equal(["a-two", "a-one"], firstPage.Select(vault => vault.Name));
    }

    [Fact]
    public async Task Environments_GroupedByProject_PutTheEnvironmentsWithoutProjectFirst()
    {
        _db.Environments.AddRange(
            new Environment { Name = "beta-prod", ProjectId = _beta },
            new Environment { Name = "alpha-prod", ProjectId = _alpha },
            new Environment { Name = "global" });
        await _db.SaveChangesAsync(Ct);
        var repo = new EnvironmentRepository(_db);

        var (items, _) = await repo.GetEnvironmentsPagedAsync(null, null, 1, 10, ct: Ct, groupByProject: true);

        Assert.Equal(["global", "alpha-prod", "beta-prod"], items.Select(environment => environment.Name));
    }

    [Fact]
    public async Task Releases_GroupedByProject_KeepTheNewestFirstInsideEachProject()
    {
        var now = DateTime.UtcNow;
        _db.Releases.AddRange(
            new Release { ProjectId = _beta, Version = "b-1", BranchName = "main", PublishedAt = now.AddDays(-1) },
            new Release { ProjectId = _alpha, Version = "a-1", BranchName = "main", PublishedAt = now.AddDays(-3) },
            new Release { ProjectId = _alpha, Version = "a-2", BranchName = "main", PublishedAt = now.AddDays(-2) });
        await _db.SaveChangesAsync(Ct);
        var repo = new ReleaseRepository(_db);

        var (grouped, _) = await repo.GetReleasesPagedAsync(null, null, 1, 10, ct: Ct, groupByProject: true);
        var (plain, _) = await repo.GetReleasesPagedAsync(null, null, 1, 10, ct: Ct);

        Assert.Equal(["a-2", "a-1", "b-1"], grouped.Select(release => release.Version));
        Assert.Equal(["b-1", "a-2", "a-1"], plain.Select(release => release.Version));
    }

    public void Dispose() => _db.Dispose();
}
