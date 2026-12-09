using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public sealed class StatementOptimizerModel
{
    private const int LegacyModelVersion = 70;

    private const int FirstNewEstimatorLevel = 120;

    private const int GlobalHotfixTraceFlag = 4199;

    private const int ForceLegacyTraceFlag = 9481;

    private const int ForceNewTraceFlag = 2312;

    private const int DisableLevelHintTraceFlag = 11041;

    private readonly OptimizerEnvironment _environment;

    private readonly int? _levelHint;

    private readonly bool _forceLegacy;

    private readonly bool _forceDefault;

    private readonly bool _hintHotfix;

    private readonly IReadOnlySet<int> _statementTraceFlags;

    private readonly List<Assumption> _assumptions;

    internal StatementOptimizerModel(OptimizerEnvironment environment, IList<OptimizerHint> hints, HintSource source, bool hintsCertain)
    {
        _environment = environment;
        EffectiveHints = hints;
        Source = source;
        HintsCertain = hintsCertain;
        var pins = !environment.IgnoresStatementPins;
        _levelHint = pins ? StatementHints.CompatibilityLevelOverride(hints) : null;
        _forceLegacy = pins && StatementHints.ForcesLegacyCardinalityEstimation(hints);
        _forceDefault = pins && StatementHints.ForcesDefaultCardinalityEstimation(hints);
        _hintHotfix = StatementHints.UsesHint(hints, "ENABLE_QUERY_OPTIMIZER_HOTFIXES");
        _statementTraceFlags = StatementHints.QueryTraceOnFlags(hints);
        _assumptions = BuildAssumptions(pins);
    }

    public IList<OptimizerHint> EffectiveHints { get; }

    public HintSource Source { get; }

    public bool HintsCertain { get; }

    public bool PinsOptimizerLevel => _levelHint is not null;

    public int? LanguageLevel => _environment.LanguageLevel;

    public Knowledge LanguageAtLeast(int level) => _environment.LanguageAtLeast(level);

    public int? OptimizerLevel => Settle(LevelUnder);

    public int? PreOptimizerLevel => _levelHint ?? _environment.DatabaseLevel;

    public Knowledge PreOptimizerLevelAtLeast(int level) => OptimizerEnvironment.Compare(PreOptimizerLevel, level);

    public Knowledge OptimizerLevelAtLeast(int level) => Decide(assumption => LevelUnder(assumption) is { } actual ? actual >= level : null);

    public Knowledge GatedAtLeast(int level) => Decide(assumption =>
        HotfixUnder(assumption) ? true : LevelUnder(assumption) is { } actual ? actual >= level : null);

    public Knowledge HotfixSwitch => Decide(assumption => HotfixUnder(assumption));

    public CardinalityEstimator? Estimator => Settle(EstimatorUnder);

    public Knowledge UsesLegacyEstimator => Estimator is { } estimator
        ? estimator == CardinalityEstimator.Legacy ? Knowledge.Yes : Knowledge.No
        : Knowledge.Unknown;

    public int? CardinalityEstimationModelVersion => Settle(assumption => EstimatorUnder(assumption) switch
    {
        CardinalityEstimator.Legacy => LegacyModelVersion,
        CardinalityEstimator.New when LevelUnder(assumption) is { } level => level switch
        {
            < 130 => 120,
            _ => level / 10 * 10,
        },
        _ => (int?)null,
    });

    private readonly record struct Assumption(bool HotfixTraceFlag, bool ForceLegacyTraceFlag, bool ForceNewTraceFlag, bool LevelHintDisabled, bool LegacyScoped, bool HotfixScoped);

    private List<Assumption> BuildAssumptions(bool pins)
    {
        IEnumerable<bool> Options(bool statementSupplied, bool? known) =>
            statementSupplied ? [true] : known is { } value ? [value] : [false, true];

        IEnumerable<bool> GlobalFlag(int flag, bool statementSupplied) =>
            Options(statementSupplied, _environment.GlobalTraceFlags is { } flags ? flags.Contains(flag) : null);

        var result = new List<Assumption>();
        foreach (var hotfixTraceFlag in GlobalFlag(GlobalHotfixTraceFlag, _statementTraceFlags.Contains(GlobalHotfixTraceFlag)))
        foreach (var forceLegacyTraceFlag in GlobalFlag(ForceLegacyTraceFlag, pins && _statementTraceFlags.Contains(ForceLegacyTraceFlag)))
        foreach (var forceNewTraceFlag in GlobalFlag(ForceNewTraceFlag, pins && _statementTraceFlags.Contains(ForceNewTraceFlag)))
        foreach (var levelHintDisabled in GlobalFlag(DisableLevelHintTraceFlag, statementSupplied: false))
        foreach (var legacyScoped in Options(false, _environment.LegacyCardinalityEstimation))
        foreach (var hotfixScoped in Options(false, _environment.QueryOptimizerHotfixes))
        {
            result.Add(new Assumption(hotfixTraceFlag, forceLegacyTraceFlag, forceNewTraceFlag, levelHintDisabled, legacyScoped, hotfixScoped));
        }

        return result;
    }

    private int? LevelUnder(Assumption assumption) =>
        _levelHint is { } hinted && !assumption.LevelHintDisabled ? hinted : _environment.DatabaseLevel;

    private bool HotfixUnder(Assumption assumption) =>
        _hintHotfix || assumption.HotfixTraceFlag || assumption.HotfixScoped;

    private CardinalityEstimator? EstimatorUnder(Assumption assumption)
    {
        if (_forceLegacy)
        {
            return CardinalityEstimator.Legacy;
        }

        var level = LevelUnder(assumption);
        CardinalityEstimator? ByLevel() => level is { } actual
            ? actual >= FirstNewEstimatorLevel ? CardinalityEstimator.New : CardinalityEstimator.Legacy
            : null;

        if (_forceDefault)
        {
            return ByLevel();
        }

        var legacyRequested = assumption.LegacyScoped || assumption.ForceLegacyTraceFlag;
        if (assumption.ForceNewTraceFlag)
        {
            return legacyRequested ? ByLevel() : CardinalityEstimator.New;
        }

        return legacyRequested ? CardinalityEstimator.Legacy : ByLevel();
    }

    private T? Settle<T>(Func<Assumption, T?> project) where T : struct
    {
        T? settled = null;
        var first = true;
        foreach (var assumption in _assumptions)
        {
            var value = project(assumption);
            if (first)
            {
                settled = value;
                first = false;
            }
            else if (!Equals(settled, value))
            {
                return null;
            }
        }

        return settled;
    }

    private Knowledge Decide(Func<Assumption, bool?> project) => Settle(project) switch
    {
        true => Knowledge.Yes,
        false => Knowledge.No,
        _ => Knowledge.Unknown,
    };
}
