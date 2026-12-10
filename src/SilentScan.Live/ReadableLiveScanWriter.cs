using System.Globalization;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Readable;
using SilentScan.Live.Catalog;
using SilentScan.Verify.Catalog;

namespace SilentScan.Live;

public static class ReadableLiveScanWriter
{
    private const string ColumnHeading = "Column";

    public static string DescribeTarget(string connectionString)
    {
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrEmpty(builder.DataSource))
            {

                return string.IsNullOrEmpty(builder.InitialCatalog) ? "the connected database" : builder.InitialCatalog;
            }

            var database = string.IsNullOrEmpty(builder.InitialCatalog) ? "(default database)" : builder.InitialCatalog;
            return $"{builder.DataSource}/{database}";
        }
        catch (ArgumentException)
        {
            return "the connected database";
        }
    }

    public static string Write(LiveScanResult result, string databaseLabel, ReadableStyle style, ReadableVerbosity verbosity = ReadableVerbosity.Brief)
    {
        ArgumentNullException.ThrowIfNull(result);

        List<ReadableBlock> blocks = [new ReadableBlock.Heading(1, $"SilentScan live scan - {databaseLabel}")];
        blocks.AddRange(Connection(result));
        blocks.AddRange(MigrationAdvisorySection(result.MigrationAdvisory, verbosity));
        blocks.AddRange(LineageParity(result, verbosity));
        blocks.AddRange(PlanCacheEvidence(result));
        blocks.AddRange(WorkloadFindings(result));

        blocks.AddRange(ReadableScanReportWriter.BuildSections(result.Report, headingLevel: 2, verbosity: verbosity));
        blocks.AddRange(UnanalyzableModules(result, verbosity));

        return ReadableDocumentRenderer.Render(new ReadableDocument(blocks), style);
    }

    private static IEnumerable<ReadableBlock> MigrationAdvisorySection(CompatibilityMigrationAdvisory? advisory, ReadableVerbosity verbosity)
    {
        if (advisory is null)
        {
            yield break;
        }

        var currentLevelText = advisory.CurrentCompatibilityLevel?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var targetLevelText = advisory.TargetCompatibilityLevel.ToString(CultureInfo.InvariantCulture);
        var currentCeText = advisory.CurrentLegacyCardinalityEstimation switch
        {
            true => "legacy",
            false => "default",
            null => "unknown",
        };
        var targetCeText = advisory.TargetLegacyCardinalityEstimation ? "legacy" : "default";

        yield return new ReadableBlock.Heading(2, "Compatibility migration advisory");
        yield return new ReadableBlock.Paragraph(
            $"Target: compatibility level {currentLevelText} -> {targetLevelText}, cardinality estimator {currentCeText} -> {targetCeText}. " +
            "Statement-level compatibility hints, plan guides and Query Store hints pin optimizer plans, not conversion or date-result semantics.");

        yield return new ReadableBlock.Table(
            ["Silent result changes", "Resolved by upgrade", "Blocked by statement pins", "Introduced at target", "Pinned statements"],
            [[
                advisory.SilentResultChanges.Count.ToString(CultureInfo.InvariantCulture),
                advisory.Resolved.Count.ToString(CultureInfo.InvariantCulture),
                advisory.BlockedByPin.Count.ToString(CultureInfo.InvariantCulture),
                advisory.Introduced.Count.ToString(CultureInfo.InvariantCulture),
                advisory.PinnedStatements.Count.ToString(CultureInfo.InvariantCulture),
            ]]);

        if (EnvironmentPinsBlock(advisory.EnvironmentPins) is { } envBlock)
        {
            yield return envBlock;
        }

        foreach (var block in MigrationChangeTable("Silent result changes across compatibility level change", advisory.SilentResultChanges))
        {
            yield return block;
        }

        foreach (var block in MigrationChangeTable("Findings resolved at target", advisory.Resolved))
        {
            yield return block;
        }

        foreach (var block in MigrationChangeTable("Findings kept in place by statement pins", advisory.BlockedByPin))
        {
            yield return block;
        }

        foreach (var block in MigrationChangeTable("Findings introduced at target", advisory.Introduced))
        {
            yield return block;
        }

        foreach (var block in PinnedStatementsBlock(advisory.PinnedStatements, verbosity))
        {
            yield return block;
        }

        if (advisory.PlanCoverage is { TotalStatements: > 0 } cov)
        {
            var covText = $"Plan simulation coverage: {cov.ModeledStatements} of {cov.TotalStatements} statement(s) modeled ({cov.UnmodeledStatements} unmodeled).";
            if (verbosity != ReadableVerbosity.Brief && cov.UnmodeledReasons.Count > 0)
            {
                var topReasons = string.Join("; ", cov.UnmodeledReasons.Take(5).Select(r => $"{r.Reason} ({r.Count})"));
                covText += $" Top unmodeled shapes: {topReasons}.";
            }

            yield return new ReadableBlock.Paragraph(covText);
        }

        foreach (var block in PlanAssessmentsBlock(advisory.PlanAssessments, verbosity))
        {
            yield return block;
        }
    }

    private static IEnumerable<ReadableBlock> PlanAssessmentsBlock(
        IReadOnlyList<SilentScan.Core.Optimizer.Migration.PlanMigrationAssessment> assessments,
        ReadableVerbosity verbosity)
    {
        if (assessments.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(3, $"Plan cost and regression assessments ({assessments.Count})");
        if (verbosity == ReadableVerbosity.Brief && assessments.Count > 20)
        {
            yield return BriefPointer(assessments.Count, "plan assessment");
            yield break;
        }

        yield return new ReadableBlock.Table(
            ["Location", "Verdict", "Current plan", "Target plan", "True cost", "Verified fix hint"],
            [.. assessments.Select(a => new List<string>
            {
                $"{a.SourcePath}:{a.Line.ToString(CultureInfo.InvariantCulture)}:{a.Column.ToString(CultureInfo.InvariantCulture)}",
                a.ScaleFactor > 1.0
                    ? $"{a.Verdict} ({a.ScaleFactor.ToString("0.#", CultureInfo.InvariantCulture)}x)"
                    : a.Verdict.ToString(),
                a.OldPlanSignature,
                a.NewPlanSignature,
                a.Verdict == SilentScan.Core.Optimizer.Migration.PlanMigrationVerdict.DataDependent
                    ? "data-dependent"
                    : $"{a.OldTrueCost.ToString("F4", CultureInfo.InvariantCulture)} -> {a.NewTrueCost.ToString("F4", CultureInfo.InvariantCulture)}",
                a.RecommendedFixHint ?? "-",
            })]);
    }

    private static ReadableBlock.Paragraph? EnvironmentPinsBlock(EnvironmentPinSummary env)
    {
        var envNotes = new List<string>();
        if (env.ActiveGlobalTraceFlags.Count > 0)
        {
            envNotes.Add($"global trace flags: {string.Join(", ", env.ActiveGlobalTraceFlags)}");
        }

        if (env.DisabledScopedConfigurations.Count > 0)
        {
            envNotes.Add($"disabled scoped configurations: {string.Join(", ", env.DisabledScopedConfigurations)}");
        }

        if (env.QueryOptimizerHotfixesEnabled)
        {
            envNotes.Add("QUERY_OPTIMIZER_HOTFIXES = ON");
        }

        if (env.PlanGuidesUnreadable)
        {
            envNotes.Add("sys.plan_guides unreadable");
        }

        if (env.QueryStoreHintsUnreadable)
        {
            envNotes.Add("sys.query_store_query_hints unreadable");
        }

        return envNotes.Count == 0 ? null : new ReadableBlock.Paragraph($"Environment pins: {string.Join("; ", envNotes)}.");
    }

    private static IEnumerable<ReadableBlock> PinnedStatementsBlock(IReadOnlyList<SilentScan.Core.Predicates.PinnedStatementInfo> pinnedStatements, ReadableVerbosity verbosity)
    {
        if (pinnedStatements.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(3, $"Pinned statements ({pinnedStatements.Count})");
        if (verbosity == ReadableVerbosity.Brief && pinnedStatements.Count > 20)
        {
            yield return BriefPointer(pinnedStatements.Count, "pinned statement");
            yield break;
        }

        yield return new ReadableBlock.Table(
            ["Location", "Pin", "Blocks target"],
            [.. pinnedStatements.Select(p => new List<string>
            {
                $"{p.SourcePath}:{p.Line.ToString(CultureInfo.InvariantCulture)}:{p.Column.ToString(CultureInfo.InvariantCulture)}",
                p.PinDescription,
                p.WillBlockTarget ? "yes" : "no",
            })]);
    }

    private static IEnumerable<ReadableBlock> MigrationChangeTable(string heading, IReadOnlyList<MigrationFindingChange> changes)
    {
        if (changes.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(3, $"{heading} ({changes.Count})");
        yield return new ReadableBlock.Table(
            ["Rule", "Location", "Confidence", "Summary"],
            [.. changes.Select(c => new List<string>
            {
                c.RuleId,
                $"{c.SourcePath}:{c.Line.ToString(CultureInfo.InvariantCulture)}:{c.Column.ToString(CultureInfo.InvariantCulture)}",
                c.Confidence.ToString(),
                c.Summary,
            })]);
    }

    private static ReadableBlock.Paragraph BriefPointer(int count, string noun) =>
        new($"{count.ToString(CultureInfo.InvariantCulture)} {noun}{(count == 1 ? string.Empty : "s")} - not listed individually here; re-run with --verbosity full to see each one.");

    private static IEnumerable<ReadableBlock> Connection(LiveScanResult result)
    {
        var catalog = result.CatalogSummary;

        yield return new ReadableBlock.Heading(2, "What was read");
        yield return new ReadableBlock.Paragraph(
            $"Read-only catalog queries only - nothing in the target database was executed. Database collation {catalog.DatabaseCollation}.");
        yield return new ReadableBlock.Table(
            ["Tables", "Columns", "Indexes", "Type aliases", "Modules analyzed"],
            [[
                catalog.TableCount.ToString(CultureInfo.InvariantCulture),
                catalog.ColumnCount.ToString(CultureInfo.InvariantCulture),
                catalog.IndexCount.ToString(CultureInfo.InvariantCulture),
                catalog.TypeAliasCount.ToString(CultureInfo.InvariantCulture),
                result.ModulesAnalyzed.ToString(CultureInfo.InvariantCulture),
            ]]);
    }

    private static IEnumerable<ReadableBlock> LineageParity(LiveScanResult result, ReadableVerbosity verbosity)
    {
        var parity = result.LineageParity;

        if (parity.Mismatches.Count > 0)
        {

            yield return new ReadableBlock.Heading(2, $"Column types this tool got wrong ({parity.Mismatches.Count})");
            yield return new ReadableBlock.Paragraph(
                "Verified against the type the server computes for this object right now (sys.dm_exec_describe_first_result_set), not against its cached sys.columns metadata, so this is a genuine inference bug in this tool. Every finding below that touches one of these columns rests on a type the pipeline got wrong - read them as suspect until this is fixed. This is the only category that fails the scan.");
            yield return new ReadableBlock.Table(
                ["View column", "Facet", "Inferred", "Live"],
                [.. parity.Mismatches.Select(m => new List<string> { $"{m.QualifiedViewName}.{m.ColumnName}", m.Facet, m.InferredValue, m.ActualValue })]);
        }

        if (parity.UncompilableObjects.Count > 0)
        {
            yield return new ReadableBlock.Heading(2, $"Objects the server cannot compile ({parity.UncompilableObjects.Count})");
            yield return new ReadableBlock.Paragraph(
                "These views/functions do not currently compile - most often they reference something that no longer exists - so the server itself cannot describe them and nothing in this report covers their columns. That is a condition of the scanned database, not a bug in this tool, so it does not fail the scan. Their cached sys.columns metadata is a fossil from when they last compiled successfully.");
            if (verbosity == ReadableVerbosity.Brief)
            {
                yield return BriefPointer(parity.UncompilableObjects.Count, "object");
            }
            else
            {
                yield return new ReadableBlock.Table(
                    ["Object", "Error", "Message"],
                    [.. parity.UncompilableObjects.Select(u => new List<string> { u.QualifiedViewName, u.ErrorNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), u.ErrorMessage })]);
            }
        }

        if (parity.StaleCachedMetadata.Count > 0)
        {
            yield return new ReadableBlock.Heading(2, $"Objects whose cached metadata is out of date ({parity.StaleCachedMetadata.Count})");
            yield return new ReadableBlock.Paragraph(
                "The server's cached column metadata for these objects disagrees with what it computes for them now - a base column's type changed after the object was created, and SQL Server does not refresh a view's or function's own cached metadata when that happens. This tool's inference agrees with the live answer, so nothing here is a finding - it is a maintenance signal for whoever owns the database (sp_refreshview / sp_refreshsqlmodule). Anything else reading these objects' metadata rather than querying them directly will see the stale type.");
            if (verbosity == ReadableVerbosity.Brief)
            {
                yield return BriefPointer(parity.StaleCachedMetadata.Count, "object");
            }
            else
            {
                yield return new ReadableBlock.Table(
                    [ColumnHeading, "Facet", "Cached", "Live"],
                    [.. parity.StaleCachedMetadata.Select(s => new List<string> { $"{s.QualifiedViewName}.{s.ColumnName}", s.Facet, s.CachedValue, s.LiveValue })]);
            }
        }

        if (parity.Unverified.Count > 0)
        {
            yield return new ReadableBlock.Heading(2, $"Columns that could not be live-verified ({parity.Unverified.Count})");
            yield return new ReadableBlock.Paragraph(
                "This tool's inference disagrees with the object's cached sys.columns metadata, but the object could not be verified against a live answer - listed rather than dropped so nothing above is read as covering them.");
            if (verbosity == ReadableVerbosity.Brief)
            {
                yield return BriefPointer(parity.Unverified.Count, "column");
            }
            else
            {
                yield return new ReadableBlock.Table(
                    [ColumnHeading, "Why", "Inferred", "Cached"],
                    [.. parity.Unverified.Select(u => new List<string> { $"{u.QualifiedViewName}.{u.ColumnName}", u.Reason, u.InferredValue, u.CachedValue })]);
            }
        }
    }

    private static IEnumerable<ReadableBlock> PlanCacheEvidence(LiveScanResult result)
    {
        if (result.PlanCacheEvidence is not { } evidence)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(2, "Confirmed by the live plan cache");

        if (evidence.UnavailableReason is { } reason)
        {
            yield return new ReadableBlock.Paragraph($"The plan cache could not be read ({reason}), so no finding below carries live evidence either way.");
            yield break;
        }

        var observed = result.RankedFindings.Where(f => f.ObservedInLivePlanCache).ToList();
        yield return new ReadableBlock.Paragraph(
            $"{evidence.PlansInspected.ToString(CultureInfo.InvariantCulture)} cached plans were inspected. " +
            (observed.Count == 0
                ? "None of the static findings below show up as an actual conversion in a cached plan - they remain what the predicate makes possible, not what the server is demonstrably doing."
                : $"{observed.Count.ToString(CultureInfo.InvariantCulture)} of the findings below are converting in a plan the server is running right now, ordered by how often that plan has executed."));

        if (observed.Count > 0)
        {
            yield return new ReadableBlock.Table(
                [ColumnHeading, "Where", "Executions"],
                [.. observed
                    .OrderByDescending(f => f.ObservedExecutionCount)
                    .ThenBy(f => f.Finding.SourcePath, StringComparer.Ordinal)
                    .Select(f => new List<string>
                    {
                        $"{f.Finding.Column.TableQualifiedName}.{f.Finding.Column.ColumnName}",
                        $"{f.Finding.SourcePath}:{f.Finding.Line.ToString(CultureInfo.InvariantCulture)}",
                        f.ObservedExecutionCount.ToString(CultureInfo.InvariantCulture),
                    })]);
        }
    }

    private static IEnumerable<ReadableBlock> WorkloadFindings(LiveScanResult result)
    {
        if (result.WorkloadFindings.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(2, $"Conversions observed in the workload, not in any scanned module ({result.WorkloadFindings.Count})");
        yield return new ReadableBlock.Paragraph(
            "The live plan cache shows these columns converting in a real, currently-cached query plan, but no CREATE PROCEDURE/VIEW/FUNCTION body this scan read produced a matching finding - almost always ad-hoc, parameterized SQL sent directly from application code rather than a stored procedure. Confirmed by the plan itself, not a static inference.");
        yield return new ReadableBlock.Table(
            [ColumnHeading, "Indexed", "Outcome", "Executions"],
            [.. result.WorkloadFindings
                .OrderByDescending(f => f.ExecutionCount)
                .Select(f => new List<string>
                {
                    $"{f.TableQualifiedName}.{f.ColumnName}",
                    f.Indexed ? "yes" : "no",
                    f.Verdict == WorkloadVerdict.ScanForced ? "forces a scan" : "degrades the seek",
                    f.ExecutionCount.ToString(CultureInfo.InvariantCulture),
                })]);
    }

    private static IEnumerable<ReadableBlock> UnanalyzableModules(LiveScanResult result, ReadableVerbosity verbosity)
    {
        if (result.UnanalyzableModules.Count == 0)
        {
            yield break;
        }

        yield return new ReadableBlock.Heading(2, $"Modules with no readable T-SQL body ({result.UnanalyzableModules.Count})");
        yield return new ReadableBlock.Paragraph(
            "These exist in the database and were deliberately not analyzed. They are listed rather than dropped so nothing above is read as covering them.");

        if (verbosity == ReadableVerbosity.Brief)
        {
            yield return BriefPointer(result.UnanalyzableModules.Count, "module");
            yield break;
        }

        yield return new ReadableBlock.Table(
            ["Module", "Type", "Why"],
            [.. result.UnanalyzableModules.Select(m => new List<string>
            {
                m.QualifiedName,
                m.ObjectTypeCode,
                DescribeUnanalyzableReason(m.Reason),
            })]);
    }

    private static string DescribeUnanalyzableReason(UnanalyzableModuleReason reason) => reason switch
    {
        UnanalyzableModuleReason.Encrypted => "encrypted (WITH ENCRYPTION)",
        UnanalyzableModuleReason.ClrAssemblyModule => "backed by a CLR assembly",
        UnanalyzableModuleReason.NonStandardModuleType => "non-standard module type (RF/R/D) - never modeled",
        UnanalyzableModuleReason.NumberedProcedureBody => "numbered procedure body #2+ - sys.sql_modules only holds body #1",
        UnanalyzableModuleReason.DatabaseTrigger => "database-scoped DDL trigger - not modeled",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unhandled UnanalyzableModuleReason."),
    };
}
