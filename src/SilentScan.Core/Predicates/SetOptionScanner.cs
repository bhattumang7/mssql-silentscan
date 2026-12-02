using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class SetOptionScanner
{
    private static readonly (SetOptions Flag, bool TriggerIsOn, SetOptionFindingKind Kind)[] SyntaxOnlyTriggers =
    [
        (SetOptions.NumericRoundAbort, true, SetOptionFindingKind.NumericRoundabortOnBlocksIndexedFeature),
        (SetOptions.AnsiWarnings, false, SetOptionFindingKind.AnsiWarningsOffBlocksIndexedFeature),
        (SetOptions.ConcatNullYieldsNull, false, SetOptionFindingKind.ConcatNullYieldsNullOffBlocksIndexedFeature),
        (SetOptions.AnsiPadding, false, SetOptionFindingKind.AnsiPaddingOffBlocksIndexedFeature),
    ];

    public static IReadOnlyList<SetOptionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule();
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(parseResult, catalog, rule);
    }

    internal static SetStatementRule CreateRule() => new();

    internal static IReadOnlyList<SetOptionFinding> Harvest(SqlParseResult parseResult, DatabaseCatalog catalog, SetStatementRule rule)
    {
        var moduleQualifiedName = parseResult.SourcePath;
        var findings = new List<SetOptionFinding>();

        var isAdHocScript = IsAdHocScript(parseResult.Fragment);

        var quotedIdentifierOff = isAdHocScript
            ? SetOptionByStatementResolver.ResolveFinal(parseResult.Fragment, SetOptions.QuotedIdentifier, setting: false).MustSet
            : catalog.TryGetModuleUsesQuotedIdentifier(moduleQualifiedName, out var usesQuotedIdentifier) && !usesQuotedIdentifier;

        var ansiNullsOff = isAdHocScript
            ? SetOptionByStatementResolver.ResolveFinal(parseResult.Fragment, SetOptions.AnsiNulls, setting: false).MustSet
            : catalog.TryGetModuleUsesAnsiNulls(moduleQualifiedName, out var usesAnsiNulls) && !usesAnsiNulls;

        if (!quotedIdentifierOff && !ansiNullsOff && rule.MatchedStatements.Count == 0)
        {

            return findings;
        }

        if (!ModuleReachableObjectWalker.TryFindTouch(parseResult.Fragment, catalog, out var touch))
        {
            return findings;
        }

        if (quotedIdentifierOff)
        {
            findings.Add(new SetOptionFinding(
                SetOptionFindingKind.QuotedIdentifierOffBlocksIndexedFeature, moduleQualifiedName, parseResult.SourcePath,
                parseResult.Fragment.StartLine, parseResult.Fragment.StartColumn,
                touch.ObjectQualifiedName, touch.IndexName, touch.IsIndexedView,
                TouchedIsComputedColumnIndex: touch.IsComputedColumnIndex));
        }

        if (ansiNullsOff)
        {
            findings.Add(new SetOptionFinding(
                SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature, moduleQualifiedName, parseResult.SourcePath,
                parseResult.Fragment.StartLine, parseResult.Fragment.StartColumn,
                touch.ObjectQualifiedName, touch.IndexName, touch.IsIndexedView,
                TouchedIsComputedColumnIndex: touch.IsComputedColumnIndex));
        }

        foreach (var (statement, flag, kind) in rule.MatchedStatements)
        {
            if (!rule.StaysInEffectForATouch(statement, flag, touch.Offsets))
            {
                continue;
            }

            findings.Add(new SetOptionFinding(
                kind, moduleQualifiedName, parseResult.SourcePath,
                statement.StartLine, statement.StartColumn,
                touch.ObjectQualifiedName, touch.IndexName, touch.IsIndexedView,
                TouchedIsComputedColumnIndex: touch.IsComputedColumnIndex));
        }

        return findings;
    }

    private static bool IsAdHocScript(TSqlFragment fragment)
    {
        var collector = new ModuleNameCollector();
        fragment.Accept(collector);
        return collector.Names.Count == 0;
    }

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class SetStatementRule : IModuleRule
    {
        public List<(PredicateSetStatement Statement, SetOptions Flag, SetOptionFindingKind Kind)> MatchedStatements { get; } = [];

        private readonly List<PredicateSetStatement> _allSetStatements = [];

        public bool StaysInEffectForATouch(PredicateSetStatement statement, SetOptions flag, IReadOnlyList<int> touchOffsets) =>
            touchOffsets.Any(touchOffset => touchOffset > statement.StartOffset
                && !_allSetStatements.Any(other =>
                    other.StartOffset > statement.StartOffset && other.StartOffset < touchOffset
                    && (SetOptionByStatementResolver.OptionsSetBy(other.Options) & flag) != 0 && other.IsOn != statement.IsOn));

        public void OnEnterPredicateSetStatement(PredicateSetStatement node, ModuleWalker walker)
        {
            _allSetStatements.Add(node);
            foreach (var (flag, triggerIsOn, kind) in SyntaxOnlyTriggers)
            {
                if ((SetOptionByStatementResolver.OptionsSetBy(node.Options) & flag) != 0 && node.IsOn == triggerIsOn)
                {
                    MatchedStatements.Add((node, flag, kind));
                }
            }
        }
    }
}
