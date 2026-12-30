// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Analysis.Quality;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Tests.Shared;

/// <summary>The real reader of the settings of a run, on the database of the test.</summary>
internal static class RunQualitySettingsKit
{
    public static IRunQualitySettingsReader ReaderOf(AppDbContext db, ILogger<QualitySettingsService>? logger = null)
    {
        var repository = new QualitySettingsRepository(db);
        return new RunQualitySettingsReader(repository, new QualitySettingsService(
            repository, new StoredQualityDecidingRuleSource(new AnalysisRepository(db)), Substitute.For<IAuditService>(), logger ?? NullLogger<QualitySettingsService>.Instance));
    }
}
