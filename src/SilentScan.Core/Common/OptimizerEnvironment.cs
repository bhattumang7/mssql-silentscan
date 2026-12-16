using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Common;

public sealed partial class OptimizerEnvironment
{
    private readonly IReadOnlyList<GuideEntry> _planGuides;

    private readonly IReadOnlyList<GuideEntry> _queryStoreHints;

    private readonly bool _hintSourcesUnreadable;

    private OptimizerEnvironment(
        int? databaseLevel,
        bool? legacyCardinalityEstimation,
        bool? queryOptimizerHotfixes,
        IReadOnlySet<int>? globalTraceFlags,
        bool ignoresStatementPins,
        HintSources hintSources,
        int? engineMaximumLevel = null)
    {
        EngineMaximumLevel = engineMaximumLevel;
        DatabaseLevel = databaseLevel;
        LegacyCardinalityEstimation = legacyCardinalityEstimation;
        QueryOptimizerHotfixes = queryOptimizerHotfixes;
        GlobalTraceFlags = globalTraceFlags;
        IgnoresStatementPins = ignoresStatementPins;
        _planGuides = hintSources.PlanGuides;
        _queryStoreHints = hintSources.QueryStoreHints;
        _hintSourcesUnreadable = hintSources.Unreadable;
    }

    private readonly record struct HintSources(IReadOnlyList<GuideEntry> PlanGuides, IReadOnlyList<GuideEntry> QueryStoreHints, bool Unreadable);

    public int? DatabaseLevel { get; }

    public int? EngineMaximumLevel { get; }

    public bool? LegacyCardinalityEstimation { get; }

    public bool? QueryOptimizerHotfixes { get; }

    public IReadOnlySet<int>? GlobalTraceFlags { get; }

    public bool IgnoresStatementPins { get; }

    public int? LanguageLevel => DatabaseLevel;

    public static OptimizerEnvironment From(DatabaseCatalog catalog) =>
        catalog.OptimizerEnvironmentOverride ?? new(
            catalog.CompatibilityLevel,
            catalog.LegacyCardinalityEstimationEnabled,
            catalog.QueryOptimizerHotfixesEnabled,
            catalog.EnabledGlobalTraceFlags,
            ignoresStatementPins: false,
            new HintSources(
                [.. catalog.PlanGuides
                    .Where(guide => !string.Equals(guide.Scope, "TEMPLATE", StringComparison.OrdinalIgnoreCase))
                    .Select(guide => new GuideEntry(guide.ScopeObjectQualifiedName, guide.Scope, Normalize(guide.StatementText), guide.HintText))],
                [.. catalog.QueryStoreHints.Select(hint => new GuideEntry(hint.ObjectQualifiedName, "QUERY_STORE", Normalize(hint.StatementText), hint.HintText))],
                catalog.PlanGuidesUnreadable || catalog.QueryStoreHintsUnreadable),
            catalog.EngineMajorVersion is { } major ? major * 10 : null);

    public static OptimizerEnvironment ForLevel(int? databaseLevel) => new(
        databaseLevel,
        legacyCardinalityEstimation: false,
        queryOptimizerHotfixes: false,
        globalTraceFlags: new HashSet<int>(),
        ignoresStatementPins: false,
        new HintSources([], [], Unreadable: false));

    public OptimizerEnvironment Retarget(int databaseLevel, bool? legacyCardinalityEstimation, bool ignoreStatementPins, bool? queryOptimizerHotfixes = null) => new(
        databaseLevel,
        legacyCardinalityEstimation,
        queryOptimizerHotfixes ?? QueryOptimizerHotfixes,
        GlobalTraceFlags,
        ignoreStatementPins,
        new HintSources(_planGuides, _queryStoreHints, _hintSourcesUnreadable));

    public Knowledge LanguageAtLeast(int level) => Compare(LanguageLevel, level);

    public static Knowledge Compare(int? actual, int minimum) =>
        actual is not { } known ? Knowledge.Unknown : Verdict(known >= minimum);

    private static Knowledge Verdict(bool holds) => holds ? Knowledge.Yes : Knowledge.No;

    public StatementOptimizerModel ForStatement(IList<OptimizerHint> inlineHints, string? moduleName = null, string? statementText = null)
    {
        var (hints, source, certain) = Resolve(inlineHints, moduleName, statementText);
        return new StatementOptimizerModel(this, hints, source, certain);
    }

    public StatementOptimizerModel ForStatement(TSqlFragment statement, IList<OptimizerHint> inlineHints, string? moduleName = null) =>
        ForStatement(inlineHints, moduleName, HasHintSources ? FragmentTextRenderer.SourceText(statement, statement.LastTokenIndex) : null);

    private bool HasHintSources => _planGuides.Count + _queryStoreHints.Count > 0;

    private (IList<OptimizerHint> Hints, HintSource Source, bool Certain) Resolve(IList<OptimizerHint> inlineHints, string? moduleName, string? statementText)
    {
        var normalized = statementText is null ? null : Normalize(statementText);
        var certain = !_hintSourcesUnreadable;

        var (storeMatch, storeUnmatched) = Match(_queryStoreHints, moduleName, normalized, includeBatchScoped: moduleName is null);
        var (guideMatch, guideUnmatched) = Match(_planGuides, moduleName, normalized, includeBatchScoped: moduleName is null);
        certain &= !storeUnmatched && !(guideUnmatched && storeMatch is null);

        if (storeMatch is not null)
        {
            return StatementHints.ParseHintText(storeMatch.HintText ?? string.Empty) is { } parsed
                ? (parsed, HintSource.QueryStore, certain)
                : (inlineHints, HintSource.QueryStore, false);
        }

        if (guideMatch is not null)
        {
            return guideMatch.HintText is not null && StatementHints.ParseHintText(guideMatch.HintText) is { } parsed
                ? (parsed, HintSource.PlanGuide, certain)
                : (inlineHints, HintSource.PlanGuide, false);
        }

        return (inlineHints, HintSource.Inline, certain);
    }

    private static (GuideEntry? Match, bool AnyUnmatched) Match(IReadOnlyList<GuideEntry> entries, string? moduleName, string? normalizedStatement, bool includeBatchScoped)
    {
        var candidates = entries.Where(entry => entry.ObjectName is null
            ? includeBatchScoped
            : moduleName is not null && string.Equals(entry.ObjectName, moduleName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0)
        {
            return (null, false);
        }

        var matched = normalizedStatement is null ? null : candidates.FirstOrDefault(entry => string.Equals(entry.Statement, normalizedStatement, StringComparison.Ordinal));
        return (matched, matched is null);
    }

    private static string Normalize(string statementText)
    {
        var tokens = Parsing.SqlScriptParser.Tokenize(statementText, initialQuotedIdentifiers: true, compatibilityLevel: null, out var errors);
        if (errors.Count == 0 && tokens.Count > 0)
        {
            var significant = tokens
                .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace
                    or TSqlTokenType.SingleLineComment
                    or TSqlTokenType.MultilineComment
                    or TSqlTokenType.EndOfFile))
                .Select(t => t.Text)
                .ToList();
            while (significant.Count > 0 && significant[^1] == ";")
            {
                significant.RemoveAt(significant.Count - 1);
            }

            if (significant.Count > 0)
            {
                return string.Join("\u0001", significant);
            }
        }

        return WhitespaceRun().Replace(statementText, " ").Trim().TrimEnd(';').TrimEnd();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    private sealed record GuideEntry(string? ObjectName, string Scope, string Statement, string? HintText);
}
