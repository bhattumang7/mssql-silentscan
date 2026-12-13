using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Predicates.DynamicSqlValue;
using SilentScan.Core.Reporting;
using SilentScan.Live.Catalog;
using SilentScan.Verify.Catalog;

namespace SilentScan.Live;

public static class LiveScanRunner
{
    public static async Task<LiveScanResult> RunAsync(
        string connectionString,
        bool includePlanCacheEvidence = false,
        IScanProgress? progress = null,
        bool fetchSqlFromTables = false,
        CompatibilityMigrationTarget? migrationTarget = null,
        CancellationToken cancellationToken = default)
    {
        progress ??= NullScanProgress.Instance;

        DatabaseCatalog catalog;
        using (var catalogStage = progress.Begin("reading catalog"))
        {
            catalog = await new LiveCatalogReader(connectionString).ReadAsync(cancellationToken);
            catalogStage.Complete($"{catalog.Tables.Count:N0} tables, {catalog.Tables.Sum(t => t.Columns.Count):N0} columns");
        }

        LiveModuleReadResult moduleResult;
        using (var moduleStage = progress.Begin("reading modules"))
        {
            moduleResult = await new LiveModuleReader(connectionString).ReadAsync(moduleStage, cancellationToken);
            moduleStage.Complete($"{moduleResult.Modules.Count:N0} modules");
        }

        var modules = moduleResult.Modules;
        var moduleCount = modules.Count;
        var unanalyzable = moduleResult.Unanalyzable;

        foreach (var module in modules)
        {
            catalog.AddModuleUsesQuotedIdentifier(module.QualifiedName, module.UsesQuotedIdentifier);
            catalog.AddModuleUsesAnsiNulls(module.QualifiedName, module.UsesAnsiNulls);
        }

        var defaultSchemas = await new LiveDefaultSchemaReader(connectionString).ReadAsync(cancellationToken);
        catalog.CallerDefaultSchemas = defaultSchemas;
        var moduleNames = new HashSet<string>(modules.Select(m => m.QualifiedName), catalog.IdentifierComparer);
        var procedureNames = new HashSet<string>(modules.Where(m => m.ObjectTypeCode == "P").Select(m => m.QualifiedName), catalog.IdentifierComparer);

        IEnumerable<SqlParseResult> parseResultSource(IScanStage? parseStage = null) =>
            modules.AsParallel().AsOrdered()
                .Select(m =>
                {
                    parseStage?.Advance(currentItem: m.QualifiedName);
                    var parsed = SqlScriptParser.ParseText(m.QualifiedName, m.Definition, m.UsesQuotedIdentifier, catalog.CompatibilityLevel, allowEngineDialectFallback: true);
                    ModuleSchemaNameBinding.Bind(parsed, name => ModuleSchemaNameBinding.ObjectExists(catalog, moduleNames, name), catalog.IdentifierComparer);
                    ModuleSchemaNameBinding.BindProcedureCalls(parsed, procedureNames, catalog.IdentifierComparer, defaultSchemas);
                    return parsed;
                });

        var knownPermanentTables = catalog.Tables.Where(t => t.Kind is CatalogTableKind.Table or CatalogTableKind.TableType).ToList();
        using (var extrasStage = progress.Begin("merging module-body catalog extras", moduleCount * 4))
        {
            catalog.MergeFileModeExtras(CatalogBuilder.Build(
                parseResultSource(extrasStage), catalog.DefaultCollation?.Name, catalog.TempdbCollation?.Name, catalog.IsAnsiNullDefaultOn, extrasStage, knownPermanentTables));
            extrasStage.Complete($"{catalog.Tables.Count:N0} tables");
        }
        PhaseMemory.ReleaseBetweenPhases();

        using (var dynamicExtrasStage = progress.Begin("discovering dynamic-SQL temp tables", moduleCount * 2))
        {
            var discovered = DynamicSqlTempTableDiscovery.Discover(
                parseResultSource(dynamicExtrasStage), catalog.DefaultCollation?.Name, catalog.TempdbCollation?.Name, catalog.CompatibilityLevel, catalog, dynamicExtrasStage);
            catalog.MergeFileModeExtras(discovered);
            dynamicExtrasStage.Complete($"{catalog.Tables.Count:N0} tables");
        }
        PhaseMemory.ReleaseBetweenPhases();

        LineageCatalog lineage;
        using (var lineageStage = progress.Begin("resolving lineage"))
        {
            lineage = LineageResolver.Resolve(catalog, parseResultSource(lineageStage), lineageStage);
            lineageStage.Complete($"{lineage.AllRelations.Count:N0} relations");
        }
        PhaseMemory.ReleaseBetweenPhases();

        LiveLineageParityReport parity;
        using (var parityStage = progress.Begin("checking live parity"))
        {
            parity = await new LiveLineageParityChecker(connectionString).CheckAsync(lineage, parityStage, cancellationToken);
            parityStage.Complete(
                $"{parity.Mismatches.Count:N0} mismatches, {parity.UncompilableObjects.Count:N0} uncompilable, " +
                $"{parity.StaleCachedMetadata.Count:N0} stale, {parity.Unverified.Count:N0} unverified");
        }

        List<SqlParseResult> parsedForPredicateScan;
        using (var parseStage = progress.Begin("parsing modules for predicate scan", moduleCount))
        {
            parsedForPredicateScan = parseResultSource(parseStage).ToList();
            parseStage.Complete($"{parsedForPredicateScan.Count:N0} modules");
        }

        ScanReport report;
        if (fetchSqlFromTables)
        {
            await using var fetchConnection = new SqlConnection(connectionString);
            await fetchConnection.OpenAsync(cancellationToken);
            var rowValueFetcher = new LiveTableRowValueFetcher(fetchConnection);
            report = ScanReportBuilder.BuildFromParseResults(
                parsedForPredicateScan, catalog: catalog, resolvedLineage: lineage, progress: progress,
                rowValueFetcher: rowValueFetcher);
        }
        else
        {
            report = ScanReportBuilder.BuildFromParseResults(
                parsedForPredicateScan, catalog: catalog, resolvedLineage: lineage, progress: progress);
        }


        TempTableExecShapeReport tempTableExecShape;
        using (var tempTableStage = progress.Begin("checking INSERT...EXEC temp-table shapes"))
        {
            var candidates = parseResultSource(tempTableStage)
                .SelectMany(r =>
                {
                    tempTableStage.Advance(currentItem: r.SourcePath);
                    return TempTableExecShapeCandidateScanner.Scan(r, catalog);
                })
                .ToList();
            tempTableExecShape = await new TempTableExecShapeChecker(connectionString).CheckAsync(candidates, tempTableStage, cancellationToken);
            var filteredTempTableFindings = tempTableExecShape.Findings.ToList();
            report = report.WithFindings("TempTableExecShapeScanner", filteredTempTableFindings);
            tempTableStage.Complete($"{filteredTempTableFindings.Count:N0} findings, {tempTableExecShape.Unanalyzed.Count:N0} unanalyzed");
        }
        PhaseMemory.ReleaseBetweenPhases();

        ExecResultSetsShapeReport execResultSetsShape;
        using (var execResultSetsStage = progress.Begin("checking EXEC...WITH RESULT SETS shapes"))
        {
            var candidates = parseResultSource(execResultSetsStage)
                .SelectMany(r =>
                {
                    execResultSetsStage.Advance(currentItem: r.SourcePath);
                    return ExecResultSetsShapeCandidateScanner.Scan(r, catalog);
                })
                .ToList();
            execResultSetsShape = await new ExecResultSetsShapeChecker(connectionString).CheckAsync(candidates, execResultSetsStage, cancellationToken);
            var filteredExecResultSetsFindings = execResultSetsShape.Findings.ToList();
            report = report.WithFindings("ExecResultSetsShapeScanner", filteredExecResultSetsFindings);
            execResultSetsStage.Complete($"{filteredExecResultSetsFindings.Count:N0} findings, {execResultSetsShape.Unanalyzed.Count:N0} unanalyzed");
        }
        PhaseMemory.ReleaseBetweenPhases();

        using (var databaseConfigStage = progress.Begin("reading database-level configuration flags"))
        {
            var databaseConfigFindings = (await new DatabaseConfigurationReader(connectionString).ReadAsync(cancellationToken))
                .ToList();
            report = report.WithFindings("DatabaseConfigurationScanner", databaseConfigFindings);
            databaseConfigStage.Complete($"{databaseConfigFindings.Count:N0} findings");
        }

        using (var indexDesignStage = progress.Begin("checking clustered/heap index design"))
        {

            var indexDesignFindings = IndexDesignScanner.Scan(catalog, indexDesignStage).ToList();
            report = report.WithFindings("IndexDesignScanner", indexDesignFindings);
            indexDesignStage.Complete($"{indexDesignFindings.Count:N0} findings");
        }

        using (var staleSelectStarViewStage = progress.Begin("checking SELECT * view staleness against base tables"))
        {
            var (views, _) = ViewDefinitionExtractor.Extract(parseResultSource(staleSelectStarViewStage), catalog.DefaultCollation, catalog.TypeAliases, ledger: null, staleSelectStarViewStage);
            var staleSelectStarViewFindings = StaleSelectStarViewScanner.Scan(views, catalog, staleSelectStarViewStage).ToList();
            report = report.WithFindings("StaleSelectStarViewScanner", staleSelectStarViewFindings);
            staleSelectStarViewStage.Complete($"{staleSelectStarViewFindings.Count:N0} findings");
        }

        PlanCacheEvidenceResult? planCacheEvidence = null;
        IReadOnlyList<RankedFinding> rankedFindings = [];
        IReadOnlyList<WorkloadFinding> workloadFindings = [];
        if (includePlanCacheEvidence)
        {
            var planCacheReader = new LivePlanCacheReader(connectionString);
            planCacheEvidence = await planCacheReader.ReadObservedConversionsAsync(cancellationToken: cancellationToken);
            var typedFindings = report.Find<TypedPredicateFinding>("TypedPredicateExtractor");
            rankedFindings = RankByPlanCacheEvidence(typedFindings, planCacheEvidence);

            var alreadyCovered = typedFindings
                .Select(f => (f.Column.TableQualifiedName, f.Column.ColumnName))
                .ToHashSet(TupleOrdinalIgnoreCaseComparer.Instance);
            workloadFindings = await planCacheReader.ReadWorkloadFindingsAsync(catalog, alreadyCovered, cancellationToken: cancellationToken);
        }

        CompatibilityMigrationAdvisory? migrationAdvisory = null;
        if (migrationTarget is not null)
        {
            using var migrationStage = progress.Begin("analyzing compatibility migration target");
            var hasSampleData = catalog.Tables.Any(t => t.RowCount is >= SampleDataStatisticsReader.DefaultMinimumSampleRows);
            var empirical = hasSampleData
                ? await EmpiricalWorkloadProbeCollector.CollectAsync(connectionString, parsedForPredicateScan, catalog, report.DynamicSqlUnits, cancellationToken)
                : SilentScan.Core.Optimizer.Migration.EmpiricalCardinalityContext.Empty;
            var growthScales = hasSampleData ? new[] { 1.0, 10.0 } : null;
            if (fetchSqlFromTables)
            {
                await using var migrationFetchConnection = new SqlConnection(connectionString);
                await migrationFetchConnection.OpenAsync(cancellationToken);
                var migrationRowValueFetcher = new LiveTableRowValueFetcher(migrationFetchConnection);
                migrationAdvisory = CompatibilityMigrationAnalyzer.Analyze(
                    parsedForPredicateScan,
                    catalog,
                    lineage,
                    report,
                    migrationTarget,
                    new MigrationAnalysisExtras(empirical, growthScales, migrationRowValueFetcher));
            }
            else
            {
                migrationAdvisory = CompatibilityMigrationAnalyzer.Analyze(
                    parsedForPredicateScan,
                    catalog,
                    lineage,
                    report,
                    migrationTarget,
                    new MigrationAnalysisExtras(empirical, growthScales));
            }
            migrationStage.Complete(
                $"{migrationAdvisory.SilentResultChanges.Count} silent result changes, " +
                $"{migrationAdvisory.Resolved.Count} resolved, " +
                $"{migrationAdvisory.BlockedByPin.Count} blocked by pins, " +
                $"{migrationAdvisory.Introduced.Count} introduced, " +
                $"{migrationAdvisory.PlanAssessments.Count} plan assessments");
        }

        return new LiveScanResult(
            report, LiveCatalogSummary.From(catalog), moduleCount, parity,
            unanalyzable, planCacheEvidence, rankedFindings, workloadFindings, tempTableExecShape, execResultSetsShape,
            migrationAdvisory, modules);
    }

    private static List<RankedFinding> RankByPlanCacheEvidence(
        IReadOnlyList<TypedPredicateFinding> findings, PlanCacheEvidenceResult evidence)
    {

        return findings
            .Select(f =>
            {
                var observed = evidence.TryGetExecutionCount(f.Column.TableQualifiedName, f.Column.ColumnName, out var count);
                return new RankedFinding(f, observed, count);
            })
            .OrderByDescending(r => r.ObservedInLivePlanCache)
            .ThenByDescending(r => r.ObservedExecutionCount)
            .ToList();
    }
}

public sealed record LiveScanResult(
    ScanReport Report,
    LiveCatalogSummary CatalogSummary,
    int ModulesAnalyzed,
    LiveLineageParityReport LineageParity,
    IReadOnlyList<UnanalyzableModule> UnanalyzableModules,
    PlanCacheEvidenceResult? PlanCacheEvidence,
    IReadOnlyList<RankedFinding> RankedFindings,
    IReadOnlyList<WorkloadFinding> WorkloadFindings,
    TempTableExecShapeReport TempTableExecShape,
    ExecResultSetsShapeReport ExecResultSetsShape,
    CompatibilityMigrationAdvisory? MigrationAdvisory = null,
    IReadOnlyList<LiveModule>? Modules = null);

public sealed record RankedFinding(TypedPredicateFinding Finding, bool ObservedInLivePlanCache, long ObservedExecutionCount);

internal sealed class TupleOrdinalIgnoreCaseComparer : IEqualityComparer<(string TableQualifiedName, string ColumnName)>
{
    public static readonly TupleOrdinalIgnoreCaseComparer Instance = new();

    public bool Equals((string TableQualifiedName, string ColumnName) x, (string TableQualifiedName, string ColumnName) y) =>
        string.Equals(x.TableQualifiedName, y.TableQualifiedName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(x.ColumnName, y.ColumnName, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string TableQualifiedName, string ColumnName) obj) =>
        HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableQualifiedName),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ColumnName));
}
