using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting.RuleHarness.Adapters;

internal sealed class CompositeIndexLeadingColumnRule : IPerFileRule
{
    public string Id => "CompositeIndexLeadingColumnScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => CompositeIndexLeadingColumnScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => CompositeIndexLeadingColumnScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => CompositeIndexLeadingColumnScanner.Harvest((CompositeIndexLeadingColumnScanner.Visitor)moduleRule);
}

internal sealed class OrAcrossColumnsRule : IPerFileRule
{
    public string Id => "OrAcrossColumnsScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => OrAcrossColumnsScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => OrAcrossColumnsScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => OrAcrossColumnsScanner.Harvest((OrAcrossColumnsScanner.Rule)moduleRule);
}

internal sealed class WindowPartitionVariableRule : IPerFileRule
{
    public string Id => "WindowPartitionVariableScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => WindowPartitionVariableScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => WindowPartitionVariableScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => WindowPartitionVariableScanner.Harvest((WindowPartitionVariableScanner.Rule)moduleRule);
}

internal sealed class LaterKeyPredicatesResidualRule : IPerFileRule
{
    public string Id => "LaterKeyPredicatesResidualScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => LaterKeyPredicatesResidualScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => LaterKeyPredicatesResidualScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => LaterKeyPredicatesResidualScanner.Harvest((LaterKeyPredicatesResidualScanner.Visitor)moduleRule);
}

internal sealed class MissingStatisticsRule : IPerFileRule
{
    public string Id => "MissingStatisticsScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => MissingStatisticsScanner.Scan(parseResult, context.Catalog);
    public IModuleRule? CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) =>
        context.Catalog.IsAutoCreateStatsOn != false ? null : MissingStatisticsScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => MissingStatisticsScanner.Harvest((MissingStatisticsScanner.Visitor)moduleRule);
}

internal sealed class AmbiguousDateLiteralConversionRule : IPerFileRule
{
    public string Id => "AmbiguousDateLiteralConversionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => AmbiguousDateLiteralConversionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => AmbiguousDateLiteralConversionScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => AmbiguousDateLiteralConversionScanner.Harvest((AmbiguousDateLiteralConversionScanner.Rule)moduleRule);
}

internal sealed class DateFirstDependentWeekFunctionRule : IPerFileRule
{
    public string Id => "DateFirstDependentWeekFunctionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => DateFirstDependentWeekFunctionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => DateFirstDependentWeekFunctionScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => DateFirstDependentWeekFunctionScanner.Harvest((DateFirstDependentWeekFunctionScanner.Rule)moduleRule);
}

internal sealed class CartesianJoinRule : IPerFileRule
{
    public string Id => "CartesianJoinScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => CartesianJoinScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) =>
        CartesianJoinScanner.CreateRule(parseResult.SourcePath, context.Catalog, context.Lineage.AllRelations);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => CartesianJoinScanner.Harvest((CartesianJoinScanner.Rule)moduleRule);
}

internal sealed class OuterJoinPredicateCollapseRule : IPerFileRule
{
    public string Id => "OuterJoinPredicateCollapseScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => OuterJoinPredicateCollapseScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => OuterJoinPredicateCollapseScanner.CreateRule(parseResult.SourcePath, context.Catalog, parseResult.Fragment);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => OuterJoinPredicateCollapseScanner.Harvest((OuterJoinPredicateCollapseScanner.Rule)moduleRule);
}

internal sealed class TruncateSwallowedRule : IPerFileRule
{
    public string Id => "TruncateSwallowedScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => TruncateSwallowedScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => TruncateSwallowedScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => TruncateSwallowedScanner.Harvest((TruncateSwallowedScanner.Rule)moduleRule);
}

internal sealed class CatchAllPredicateRule : IPerFileRule
{
    public string Id => "CatchAllPredicateScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => CatchAllPredicateScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => CatchAllPredicateScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => CatchAllPredicateScanner.Harvest((CatchAllPredicateScanner.Rule)moduleRule);
}

internal sealed class BareTopNoOrderByRule : IPerFileRule
{
    public string Id => "BareTopNoOrderByScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => BareTopNoOrderByScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => BareTopNoOrderByScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => BareTopNoOrderByScanner.Harvest((BareTopNoOrderByScanner.Rule)moduleRule);
}

internal sealed class VariableAccumulationOrderByExpressionRule : IPerFileRule
{
    public string Id => "VariableAccumulationOrderByExpressionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => VariableAccumulationOrderByExpressionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => VariableAccumulationOrderByExpressionScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => VariableAccumulationOrderByExpressionScanner.Harvest((VariableAccumulationOrderByExpressionScanner.Rule)moduleRule);
}

internal sealed class OrderByCollationTertiaryKeyRule : IPerFileRule
{
    public string Id => "OrderByCollationTertiaryKeyScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => OrderByCollationTertiaryKeyScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => OrderByCollationTertiaryKeyScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => OrderByCollationTertiaryKeyScanner.Harvest((OrderByCollationTertiaryKeyScanner.Visitor)moduleRule);
}

internal sealed class StringAggMissingOrderRule : IPerFileRule
{
    public string Id => "StringAggMissingOrderScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => StringAggMissingOrderScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => StringAggMissingOrderScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => StringAggMissingOrderScanner.Harvest((StringAggMissingOrderScanner.Rule)moduleRule);
}

internal sealed class ForXmlPathMissingOrderRule : IPerFileRule
{
    public string Id => "ForXmlPathMissingOrderScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => ForXmlPathMissingOrderScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => ForXmlPathMissingOrderScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => ForXmlPathMissingOrderScanner.Harvest((ForXmlPathMissingOrderScanner.Rule)moduleRule);
}

internal sealed class ForXmlAutoMissingOrderRule : IPerFileRule
{
    public string Id => "ForXmlAutoMissingOrderScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => ForXmlAutoMissingOrderScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => ForXmlAutoMissingOrderScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => ForXmlAutoMissingOrderScanner.Harvest((ForXmlAutoMissingOrderScanner.Rule)moduleRule);
}

internal sealed class ModuleIgnoredSetOptionRule : IPerFileRule
{
    public string Id => "ModuleIgnoredSetOptionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => ModuleIgnoredSetOptionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => ModuleIgnoredSetOptionScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => ModuleIgnoredSetOptionScanner.Harvest((ModuleIgnoredSetOptionScanner.Rule)moduleRule);
}

internal sealed class JsonArrayAggMissingOrderRule : IPerFileRule
{
    public string Id => "JsonArrayAggMissingOrderScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => JsonArrayAggMissingOrderScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => JsonArrayAggMissingOrderScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => JsonArrayAggMissingOrderScanner.Harvest((JsonArrayAggMissingOrderScanner.Rule)moduleRule);
}

internal sealed class JsonObjectDuplicateKeyRule : IPerFileRule
{
    public string Id => "JsonObjectDuplicateKeyScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => JsonObjectDuplicateKeyScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => JsonObjectDuplicateKeyScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => JsonObjectDuplicateKeyScanner.Harvest((JsonObjectDuplicateKeyScanner.Rule)moduleRule);
}

internal sealed class JsonPathCaseCollisionRule : IPerFileRule
{
    public string Id => "JsonPathCaseCollisionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => JsonPathCaseCollisionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => JsonPathCaseCollisionScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => JsonPathCaseCollisionScanner.Harvest((JsonPathCaseCollisionScanner.Rule)moduleRule);
}

internal sealed class JsonObjectKeyNotSupportedRule : IPerFileRule
{
    public string Id => "JsonObjectKeyNotSupportedScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => JsonObjectKeyNotSupportedScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => JsonObjectKeyNotSupportedScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => JsonObjectKeyNotSupportedScanner.Harvest((JsonObjectKeyNotSupportedScanner.Rule)moduleRule);
}

internal sealed class JsonReturningFloatRoundedRule : IPerFileRule
{
    public string Id => "JsonReturningFloatRoundedScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => JsonReturningFloatRoundedScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => JsonReturningFloatRoundedScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => JsonReturningFloatRoundedScanner.Harvest((JsonReturningFloatRoundedScanner.Rule)moduleRule);
}

internal sealed class UnistrUnpairedSurrogateRule : IPerFileRule
{
    public string Id => "UnistrUnpairedSurrogateScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => UnistrUnpairedSurrogateScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => UnistrUnpairedSurrogateScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => UnistrUnpairedSurrogateScanner.Harvest((UnistrUnpairedSurrogateScanner.Rule)moduleRule);
}

internal sealed class RegexpReplaceBackreferenceRule : IPerFileRule
{
    public string Id => "RegexpReplaceBackreferenceScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => RegexpReplaceBackreferenceScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => RegexpReplaceBackreferenceScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => RegexpReplaceBackreferenceScanner.Harvest((RegexpReplaceBackreferenceScanner.Rule)moduleRule);
}

internal sealed class RegexpDefaultCaseSensitiveOnCiColumnRule : IPerFileRule
{
    public string Id => "RegexpDefaultCaseSensitiveOnCiColumnScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => RegexpDefaultCaseSensitiveOnCiColumnScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => RegexpDefaultCaseSensitiveOnCiColumnScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => RegexpDefaultCaseSensitiveOnCiColumnScanner.Harvest((RegexpDefaultCaseSensitiveOnCiColumnScanner.Rule)moduleRule);
}

internal sealed class RegexpAccentInsensitiveColumnRule : IPerFileRule
{
    public string Id => "RegexpAccentInsensitiveColumnScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => RegexpAccentInsensitiveColumnScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => RegexpAccentInsensitiveColumnScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => RegexpAccentInsensitiveColumnScanner.Harvest((RegexpAccentInsensitiveColumnScanner.Rule)moduleRule);
}

internal sealed class WeightlessLiteralRule : IPerFileRule
{
    public string Id => "WeightlessLiteralScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => WeightlessLiteralScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => WeightlessLiteralScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => WeightlessLiteralScanner.Harvest((WeightlessLiteralScanner.Rule)moduleRule);
}

internal sealed class EditDistanceCappedComparisonRule : IPerFileRule
{
    public string Id => "EditDistanceCappedComparisonScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => EditDistanceCappedComparisonScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => EditDistanceCappedComparisonScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => EditDistanceCappedComparisonScanner.Harvest((EditDistanceCappedComparisonScanner.Rule)moduleRule);
}

internal sealed class EditDistanceMultiByteVarcharRule : IPerFileRule
{
    public string Id => "EditDistanceMultiByteVarcharScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => EditDistanceMultiByteVarcharScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => EditDistanceMultiByteVarcharScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => EditDistanceMultiByteVarcharScanner.Harvest((EditDistanceMultiByteVarcharScanner.Rule)moduleRule);
}

internal sealed class StringConcatNullRule : IPerFileRule
{
    public string Id => "StringConcatNullScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => StringConcatNullScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => StringConcatNullScanner.CreateRule(parseResult.SourcePath, context.Catalog, parseResult.Fragment);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => StringConcatNullScanner.Harvest((StringConcatNullScanner.Rule)moduleRule);
}

internal sealed class TvfCallArgumentMismatchRule : IPerFileRule
{
    public string Id => "TvfCallArgumentMismatchScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => TvfCallArgumentMismatchScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => TvfCallArgumentMismatchScanner.CreateRule(parseResult.SourcePath, context.Catalog, parseResult.Fragment);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => TvfCallArgumentMismatchScanner.Harvest((TvfCallArgumentMismatchScanner.Rule)moduleRule);
}

internal sealed class ParameterReassignmentPredicateRule : IPerFileRule
{
    public string Id => "ParameterReassignmentPredicateScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => ParameterReassignmentPredicateScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => ParameterReassignmentPredicateScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => ParameterReassignmentPredicateScanner.Harvest((ParameterReassignmentPredicateScanner.Rule)moduleRule);
}

internal sealed class NotInNullableSubqueryRule : IPerFileRule
{
    public string Id => "NotInNullableSubqueryScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => NotInNullableSubqueryScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => NotInNullableSubqueryScanner.CreateRule(parseResult.SourcePath, context.Catalog, parseResult.Fragment);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => NotInNullableSubqueryScanner.Harvest((NotInNullableSubqueryScanner.Rule)moduleRule);
}

internal sealed class NonUniqueUpdateSourceRule : IPerFileRule
{
    public string Id => "NonUniqueUpdateSourceScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => NonUniqueUpdateSourceScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => NonUniqueUpdateSourceScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => NonUniqueUpdateSourceScanner.Harvest((NonUniqueUpdateSourceScanner.Rule)moduleRule);
}

internal sealed class CheckConstraintPredicateContradictionRule : IPerFileRule
{
    public string Id => "CheckConstraintPredicateContradictionScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => CheckConstraintPredicateContradictionScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => CheckConstraintPredicateContradictionScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => CheckConstraintPredicateContradictionScanner.Harvest((CheckConstraintPredicateContradictionScanner.Rule)moduleRule);
}

internal sealed class FloatEqualityPredicateRule : IPerFileRule
{
    public string Id => "FloatEqualityPredicateScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => FloatEqualityPredicateScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => FloatEqualityPredicateScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => FloatEqualityPredicateScanner.Harvest((FloatEqualityPredicateScanner.Rule)moduleRule);
}

internal sealed class ExactApproximateComparisonRule : IPerFileRule
{
    public string Id => "ExactApproximateComparisonScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => ExactApproximateComparisonScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => ExactApproximateComparisonScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => ExactApproximateComparisonScanner.Harvest((ExactApproximateComparisonScanner.Rule)moduleRule);
}

internal sealed class DateTimeEqualityRule : IPerFileRule
{
    public string Id => "DateTimeEqualityScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => DateTimeEqualityScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => DateTimeEqualityScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => DateTimeEqualityScanner.Harvest((DateTimeEqualityScanner.Rule)moduleRule);
}

internal sealed class LevelSemanticsRule : IPerFileRule
{
    public string Id => "LevelSemanticsScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => LevelSemanticsScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => LevelSemanticsScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => LevelSemanticsScanner.Harvest((LevelSemanticsScanner.Rule)moduleRule);
}

internal sealed class CompatibilityPerformanceRule : IPerFileRule
{
    public string Id => "CompatibilityPerformanceScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => CompatibilityPerformanceScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => CompatibilityPerformanceScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => CompatibilityPerformanceScanner.Harvest((CompatibilityPerformanceScanner.Rule)moduleRule);
}

internal sealed class FloatOrderDependentAggregateRule : IPerFileRule
{
    public string Id => "FloatOrderDependentAggregateScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => FloatOrderDependentAggregateScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => FloatOrderDependentAggregateScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => FloatOrderDependentAggregateScanner.Harvest((FloatOrderDependentAggregateScanner.Rule)moduleRule);
}

internal sealed class IsNullReplacementValueTruncationRule : IPerFileRule
{
    public string Id => "IsNullReplacementValueTruncationScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => IsNullReplacementValueTruncationScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => IsNullReplacementValueTruncationScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => IsNullReplacementValueTruncationScanner.Harvest((IsNullReplacementValueTruncationScanner.Rule)moduleRule);
}

internal sealed class IndexCoverageRule : IPerFileRule
{
    public string Id => "IndexCoverageScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => IndexCoverageScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => IndexCoverageScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => IndexCoverageScanner.Harvest((IndexCoverageScanner.Visitor)moduleRule);
}

internal sealed class SelfReferencingDmlRule : IPerFileRule
{
    public string Id => "SelfReferencingDmlScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => SelfReferencingDmlScanner.Scan(parseResult, context.Catalog, context.ViewExpansionMap);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => SelfReferencingDmlScanner.CreateRule(parseResult.SourcePath, context.Catalog, context.ViewExpansionMap);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => SelfReferencingDmlScanner.Harvest((SelfReferencingDmlScanner.Rule)moduleRule);
}

internal sealed class TransactionHygieneRule : IPerFileRule
{
    public string Id => "TransactionHygieneScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.LiteralOnly;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => TransactionHygieneScanner.Scan(parseResult);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => TransactionHygieneScanner.CreateRule(parseResult.SourcePath);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => TransactionHygieneScanner.Harvest((TransactionHygieneScanner.Rule)moduleRule);
}

internal sealed class DynamicDataMaskingRule : IPerFileRule
{
    public string Id => "DynamicDataMaskingScanner";
    public DynamicSqlApplicability DynamicSql => DynamicSqlApplicability.Always;
    public IReadOnlyList<IFinding> Scan(SqlParseResult parseResult, RuleContext context, object? state) => DynamicDataMaskingScanner.Scan(parseResult, context.Catalog);
    public IModuleRule CreateModuleRule(SqlParseResult parseResult, RuleContext context, object? state) => DynamicDataMaskingScanner.CreateRule(parseResult.SourcePath, context.Catalog);
    public IReadOnlyList<IFinding> HarvestFindings(SqlParseResult parseResult, RuleContext context, object? state, IModuleRule moduleRule) => DynamicDataMaskingScanner.Harvest((DynamicDataMaskingScanner.Rule)moduleRule);
}
