using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public sealed record FlaggedStatement(string ModuleQualifiedName, int Line);

[VerifierSupport]
public sealed record PlanClaim(Func<PlanView, PlanView, bool> Holds, string Description, FlaggedStatement? Statement = null);

[VerifierSupport]
public sealed class PlanView(IReadOnlyList<XElement> statements)
{
    private const string ObjectElement = "Object";

    internal IReadOnlyList<XElement> Statements => statements;

    public bool IsEmpty => statements.Count == 0;

    private IEnumerable<XElement> Operators => statements.SelectMany(s => s.DescendantsAndSelf()).Where(e => e.Name.LocalName == "RelOp");

    private static IEnumerable<XElement> Accesses(XElement relationalOperator) =>
        relationalOperator.Elements()
            .Where(access => access.Elements().Any(e => e.Name.LocalName == ObjectElement));

    private IEnumerable<(XElement Operator, XElement Access, XElement Object)> Reads =>
        from relationalOperator in Operators
        from access in Accesses(relationalOperator)
        from target in access.Elements()
        where target.Name.LocalName == ObjectElement
        select (relationalOperator, access, target);

    private static bool IsSeek(XElement access) => access.Elements().Any(e => e.Name.LocalName == "SeekPredicates");

    private static bool IsLookup(XElement relationalOperator, XElement access) =>
        (string?)access.Attribute("Lookup") is "1" or "true" || PhysicalOp(relationalOperator) == "RID Lookup";

    private static string? PhysicalOp(XElement relationalOperator) => (string?)relationalOperator.Attribute("PhysicalOp");

    private const string IndexAttribute = "Index";

    private const string TableAttribute = "Table";

    private const string ColumnAttribute = "Column";

    private static bool Named(XElement element, string attribute, string? name) =>
        name is null || string.Equals(((string?)element.Attribute(attribute))?.Trim('[', ']'), name, StringComparison.OrdinalIgnoreCase);

    public bool HasSort => Operators.Any(e => PhysicalOp(e)?.Contains("Sort", StringComparison.Ordinal) == true);

    public bool HasNonParallelReason(string reason) =>
        statements.SelectMany(s => s.DescendantsAndSelf()).Any(e => (string?)e.Attribute("NonParallelPlanReason") == reason);

    public bool HasParallelOperator => Operators.Any(e => PhysicalOp(e) == "Parallelism");

    public bool JoinsOnAKey => Operators.Any(e => PhysicalOp(e) is "Hash Match" or "Merge Join");

    public bool HasSeparateColumnstoreWrite(string table) =>
        Operators
            .Select(op => op.Elements().Elements(ShowPlanXml.Namespace + "Object").ToList())
            .Any(objects => objects.Count > 0
                && PhysicalOpWrites(objects[0])
                && objects.All(o => (string?)o.Attribute("Storage") == "ColumnStore" && Named(o, TableAttribute, table)));

    private static bool PhysicalOpWrites(XElement writtenObject) =>
        writtenObject.Parent?.Parent is { } op
        && PhysicalOp(op) is { } name
        && (name.EndsWith("Update", StringComparison.Ordinal) || name.EndsWith("Delete", StringComparison.Ordinal) || name.EndsWith("Insert", StringComparison.Ordinal));

    public bool Evaluates(string fragment, string column) =>
        statements
            .SelectMany(s => s.Descendants().Attributes("ScalarString"))
            .Any(a => a.Value.Contains(fragment, StringComparison.Ordinal) && a.Value.Contains("[" + column + "]", StringComparison.OrdinalIgnoreCase));

    public bool AggregatesInsideTheScan() =>
        statements.SelectMany(s => s.DescendantsAndSelf()).Attributes("ActualLocallyAggregatedRows").Any(a => a.Value != "0");

    public bool RunsInParallel() => Operators.Any(op => PhysicalOp(op) == "Parallelism");

    public double? TableFunctionEstimate(string function) =>
        Operators
            .Where(op => PhysicalOp(op) == "Table-valued function"
                && op.Elements().Elements(ShowPlanXml.Namespace + "Object").Any(o => Named(o, TableAttribute, function)))
            .Select(op => double.TryParse((string?)op.Attribute("EstimateRows"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rows) ? rows : (double?)null)
            .FirstOrDefault(rows => rows is not null);

    public bool SeeksIndex(string index) => Reads.Any(read => Named(read.Object, IndexAttribute, index) && IsSeek(read.Access));

    public bool ReadsAnIndexStartingWith(string prefix) =>
        Reads.Any(read => ((string?)read.Object.Attribute(IndexAttribute))?.Trim('[', ']').StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true);

    public bool SeeksAnIndexStartingWith(string prefix) =>
        Reads.Any(read => ((string?)read.Object.Attribute(IndexAttribute))?.Trim('[', ']').StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true && IsSeek(read.Access));

    public bool ScansTable(string table) => Reads.Any(read => Named(read.Object, TableAttribute, table) && !IsSeek(read.Access));

    public bool ScansIndex(string index) => Reads.Any(read => Named(read.Object, IndexAttribute, index) && !IsSeek(read.Access));

    public bool UsesSpatialIndex => Reads.Any(read => (string?)read.Object.Attribute("IndexKind") == "Spatial");

    public bool UsesSelectiveXmlIndex => Reads.Any(read => ((string?)read.Object.Attribute(TableAttribute))?.StartsWith("[xml_sxi_table_", StringComparison.Ordinal) == true);

    public bool UsesIndex(string index) => Reads.Any(read => Named(read.Object, IndexAttribute, index));

    public bool SeeksColumn(string? table, string column) =>
        Reads.Any(read => !IsLookup(read.Operator, read.Access)
            && SeekRangeColumns(read.Access).Any(reference => Named(reference, TableAttribute, table) && Named(reference, ColumnAttribute, column)));

    private static IEnumerable<XElement> SeekRangeColumns(XElement access) =>
        access.Elements()
            .Where(e => e.Name.LocalName == "SeekPredicates")
            .SelectMany(seek => seek.Descendants())
            .Where(e => e.Name.LocalName == "RangeColumns")
            .SelectMany(range => range.Elements());

    public bool SeeksColumnThrough(string index, string? table, string column) =>
        Reads.Any(read => !IsLookup(read.Operator, read.Access)
            && Named(read.Object, IndexAttribute, index)
            && SeekRangeColumns(read.Access).Any(reference => Named(reference, TableAttribute, table) && Named(reference, ColumnAttribute, column)));

    public bool LeavesResidualBesideSeek(string? table, string column) =>
        Reads.Any(read => !IsLookup(read.Operator, read.Access)
            && IsSeek(read.Access)
            && Named(read.Object, TableAttribute, table)
            && read.Access.Elements()
                .Where(e => e.Name.LocalName == "Predicate")
                .SelectMany(predicate => predicate.Descendants())
                .Any(reference => reference.Name.LocalName == "ColumnReference" && Named(reference, TableAttribute, table) && Named(reference, ColumnAttribute, column)));

    public int PartitionsAccessed(string table) =>
        Reads
            .Where(read => Named(read.Object, TableAttribute, table))
            .SelectMany(read => read.Operator.Descendants().Where(e => e.Name.LocalName == "PartitionsAccessed"))
            .Select(access => int.TryParse((string?)access.Attribute("PartitionCount"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : 0)
            .DefaultIfEmpty(0)
            .Max();

    public int UnconditionalTableReads =>
        Reads
            .Where(read => (string?)read.Object.Attribute(TableAttribute) is not null && !BehindStartupFilter(read.Operator))
            .Select(read => read.Operator)
            .Distinct()
            .Count();

    private static bool BehindStartupFilter(XElement relationalOperator) =>
        relationalOperator.Ancestors()
            .Where(ancestor => ancestor.Name.LocalName == "RelOp")
            .Any(ancestor => ancestor.Elements().Any(e => e.Name.LocalName == "Filter" && (string?)e.Attribute("StartupExpression") is "1" or "true"));

    public int AccessesOf(string table) => Reads.Count(read => Named(read.Object, TableAttribute, table));

    public int LookupsOf(string table) => Reads.Count(read => Named(read.Object, TableAttribute, table) && IsLookup(read.Operator, read.Access));

    public bool InsertsInSerialZone =>
        Operators.Any(e => PhysicalOp(e) == "Parallelism")
        && Operators.Any(e => PhysicalOp(e)?.Contains("Insert", StringComparison.Ordinal) == true && (string?)e.Attribute("Parallel") != "1");

    public bool InsertsInParallelZone =>
        Operators.Any(e => PhysicalOp(e)?.Contains("Insert", StringComparison.Ordinal) == true && (string?)e.Attribute("Parallel") == "1");

    public int Aggregates => Operators.Count(o => (string?)o.Attribute("LogicalOp") is "Aggregate" or "Partial Aggregate");
}

[VerifierSupport]
internal static class PlanClaims
{
    public static PlanClaim SeekGained(string index, string table, string column) =>
        new(
            (baseline, perturbed) => !baseline.SeeksColumn(table, column) && perturbed.SeeksIndex(index),
            $"a seek on [{column}] through [{index}] that the statement did not have before");

    public static PlanClaim FullScanReplacedByTheProbeIndex(string table) =>
        new(
            (baseline, perturbed) => baseline.ScansTable(table) && !perturbed.ScansTable(table) && perturbed.ReadsAnIndexStartingWith("silentscan_probe_"),
            $"a scan of [{table}] replaced by a read through an index the probe added");

    public static PlanClaim TertiaryOrderSortLost(string column) =>
        new(
            (baseline, perturbed) => baseline.Evaluates("tertiary_weights", column) && baseline.HasSort && !perturbed.Evaluates("tertiary_weights", column) && !perturbed.HasSort,
            $"a Sort on a hidden tertiary_weights key for [{column}] that disappears under a collation without the tertiary flag");

    public static PlanClaim KeyedJoinGained() =>
        new(
            (baseline, perturbed) => !baseline.JoinsOnAKey && perturbed.JoinsOnAKey,
            "a hash or merge join that the statement could not use before");

    public static PlanClaim SeekGainedThroughProbeIndex(string table, string column) =>
        new(
            (baseline, perturbed) => !baseline.SeeksColumn(table, column) && perturbed.SeeksAnIndexStartingWith("silentscan_probe_"),
            $"a seek on [{column}] through an index the probe added that the statement did not have before");

    public static PlanClaim SeekOnEveryColumnGained(string? table, IReadOnlyList<string> columns) =>
        new(
            (baseline, perturbed) => columns.All(column => !baseline.SeeksColumn(table, column))
                && columns.All(column => perturbed.SeeksColumn(table, column)),
            $"a seek on each of [{string.Join("], [", columns)}] that the statement did not have before");

    public static PlanClaim ResidualBecomesSeek(string index, string table, string column) =>
        new(
            (baseline, perturbed) => baseline.LeavesResidualBesideSeek(table, column) && perturbed.SeeksColumnThrough(index, table, column),
            $"a seek on [{column}] through [{index}] where the statement had it only as a residual predicate beside a seek");

    public static PlanClaim SeekLost(string? table, string column, FlaggedStatement? statement = null) =>
        new(
            (baseline, perturbed) => baseline.SeeksColumn(table, column) && !perturbed.SeeksColumn(table, column),
            $"a seek on [{column}] that is lost",
            statement);

    public static PlanClaim SeekAppears(string? table, string column, FlaggedStatement statement) =>
        new(
            (baseline, perturbed) => !baseline.SeeksColumn(table, column) && perturbed.SeeksColumn(table, column),
            $"a seek on [{column}] that the statement did not have before",
            statement);

    public static PlanClaim MorePartitionsRead(string table) =>
        new(
            (baseline, perturbed) => baseline.PartitionsAccessed(table) is > 0 and var before && perturbed.PartitionsAccessed(table) > before,
            $"more partitions of [{table}] read than before",
            null);

    public static PlanClaim SpatialIndexLost() =>
        new(
            (baseline, perturbed) => baseline.UsesSpatialIndex && !perturbed.UsesSpatialIndex,
            "a spatial index that the statement stops using");

    public static PlanClaim SelectiveXmlIndexLost() =>
        new(
            (baseline, perturbed) => baseline.UsesSelectiveXmlIndex && !perturbed.UsesSelectiveXmlIndex,
            "a selective XML index that the statement stops using");

    public static PlanClaim MoreMemberTablesRead() =>
        new(
            (baseline, perturbed) => baseline.UnconditionalTableReads < perturbed.UnconditionalTableReads,
            "more member tables read unconditionally than before",
            null);

    public static PlanClaim LookupGone(string table) =>
        new(
            (baseline, perturbed) => baseline.LookupsOf(table) > 0 && perturbed.LookupsOf(table) == 0,
            $"a key or row lookup on [{table}] that goes away");

    public static PlanClaim MoreAccesses(string table) =>
        new(
            (baseline, perturbed) => baseline.AccessesOf(table) < perturbed.AccessesOf(table),
            $"a read of [{table}] that the engine had removed");

    public static PlanClaim FewerAccesses(string table) =>
        new(
            (baseline, perturbed) => perturbed.AccessesOf(table) < baseline.AccessesOf(table),
            $"a read of [{table}] that the engine removes");

    public static PlanClaim ForcedScanGone(string index, FlaggedStatement statement) =>
        new(
            (baseline, perturbed) => baseline.ScansIndex(index) && !baseline.SeeksIndex(index) && !perturbed.ScansIndex(index),
            $"a scan of [{index}] that only the hint causes",
            statement);

    public static PlanClaim IndexUseGained(string index, FlaggedStatement? statement = null) =>
        new(
            (baseline, perturbed) => !baseline.UsesIndex(index) && perturbed.UsesIndex(index),
            $"a use of [{index}] that the statement did not have before",
            statement);

    public static PlanClaim ObjectUseGained(string table) =>
        new(
            (baseline, perturbed) => baseline.AccessesOf(table) < perturbed.AccessesOf(table),
            $"a read of [{table}] that the module did not have before");

    public static PlanClaim InsertMovedIntoParallelZone(FlaggedStatement statement) =>
        new(
            (baseline, perturbed) => baseline.InsertsInSerialZone && perturbed.InsertsInParallelZone,
            "a table insert that runs in the parallel zone once the identity compute is gone",
            statement);

    public static PlanClaim InsertGainedParallelZone() =>
        new(
            (baseline, perturbed) => baseline.InsertsInSerialZone && perturbed.InsertsInParallelZone,
            "a table insert that runs in the parallel zone once the compatibility level is 130");

    public static PlanClaim NonParallelReasonGone(string reason) =>
        new(
            (baseline, perturbed) => baseline.HasNonParallelReason(reason) && !perturbed.HasNonParallelReason(reason),
            $"a plan that no longer reports {reason}");

    public static PlanClaim FewerAggregates(string description) =>
        new((baseline, perturbed) => perturbed.Aggregates < baseline.Aggregates, description);

    public static string ReplaceCovering(Regex pattern, string definition, int line, string replacement)
    {
        var matches = pattern.Matches(definition);
        var covering = matches.FirstOrDefault(m => LineOf(definition, m.Index) <= line && line <= LineOf(definition, m.Index + m.Length))
            ?? (matches.Count == 1 ? matches[0] : null);
        return covering is null
            ? definition
            : string.Concat(definition.AsSpan(0, covering.Index), covering.Result(replacement), definition.AsSpan(covering.Index + covering.Length));
    }

    public static bool CoversLine(string definition, string statementText, int line)
    {
        var text = statementText.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        for (var at = definition.IndexOf(text, StringComparison.Ordinal); at >= 0; at = definition.IndexOf(text, at + 1, StringComparison.Ordinal))
        {
            if (LineOf(definition, at) <= line && line <= LineOf(definition, at + text.Length))
            {
                return true;
            }
        }

        return false;
    }

    private static int LineOf(string text, int offset) => 1 + text.AsSpan(0, offset).Count('\n');
}
