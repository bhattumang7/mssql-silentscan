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
        _levelHint = pins ? StatementHints.CompatibilityLevelOverride(hints, environment.EngineMajorVersion) : null;
        _forceLegacy = pins && StatementHints.ForcesLegacyCardinalityEstimation(hints);
        _forceDefault = pins && StatementHints.ForcesDefaultCardinalityEstimation(hints);
        _hintHotfix = StatementHints.UsesHint(hints, "ENABLE_QUERY_OPTIMIZER_HOTFIXES");
        _statementTraceFlags = StatementHints.QueryTraceOnFlags(hints);
        _assumptions = BuildAssumptions(pins);
    }

    public IList<OptimizerHint> EffectiveHints { get; }

    public HintSource Source { get; }

    public bool HintsCertain { get; }

    public bool IgnoresStatementPins => _environment.IgnoresStatementPins;

    public bool PinsOptimizerLevel => _levelHint is not null;

    public int? PinnedOptimizerLevel => _levelHint;

    public bool PinsEstimator =>
        _forceLegacy
        || _forceDefault
        || (_statementTraceFlags.Contains(ForceLegacyTraceFlag) ^ _statementTraceFlags.Contains(ForceNewTraceFlag));

    public CardinalityEstimator? PinnedEstimatorAt(int? targetLevel)
    {
        if (_forceLegacy)
        {
            return CardinalityEstimator.Legacy;
        }

        if (_forceDefault)
        {
            var effectiveTarget = targetLevel ?? OptimizerLevel;
            return effectiveTarget is >= 120 ? CardinalityEstimator.New : CardinalityEstimator.Legacy;
        }

        var legacyFlag = _statementTraceFlags.Contains(ForceLegacyTraceFlag);
        var newFlag = _statementTraceFlags.Contains(ForceNewTraceFlag);
        if ((legacyFlag && !newFlag && _environment.GlobalTraceFlags?.Contains(ForceNewTraceFlag) == true)
            || (newFlag && !legacyFlag && _environment.GlobalTraceFlags?.Contains(ForceLegacyTraceFlag) == true))
        {
            var effectiveTarget = targetLevel ?? OptimizerLevel;
            return effectiveTarget is >= 120 ? CardinalityEstimator.New : CardinalityEstimator.Legacy;
        }

        return (legacyFlag, newFlag) switch
        {
            (true, false) => CardinalityEstimator.Legacy,
            (false, true) => CardinalityEstimator.New,
            _ => null,
        };
    }

    public CardinalityEstimator? PinnedEstimator => PinnedEstimatorAt(OptimizerLevel);

    public int? LanguageLevel => _environment.LanguageLevel;

    public Knowledge LanguageAtLeast(int level) => _environment.LanguageAtLeast(level);

    public int? OptimizerLevel => Settle(LevelUnder);

    public int? PreOptimizerLevel => _levelHint ?? _environment.DatabaseLevel;

    public Knowledge PreOptimizerLevelAtLeast(int level) => OptimizerEnvironment.Compare(PreOptimizerLevel, level);

    public Knowledge OptimizerLevelAtLeast(int level) => Decide(assumption => LevelUnder(assumption) is { } actual ? actual >= level : null);

    public Knowledge GatedAtLeast(int level) => Decide(assumption =>
    {
        if (HotfixUnder(assumption))
        {
            return true;
        }

        return LevelUnder(assumption) is { } actual ? actual >= level : null;
    });

    public Knowledge HotfixSwitch => Decide(assumption => HotfixUnder(assumption));

    private static readonly HashSet<int> GlobalOnlyOrPreCompileTraceFlags = [139, 10223, 11033, 11034, 11041, 11080];

    public Knowledge TraceFlagActive(int flag) => TraceFlagActiveCore(flag, includeStatementFlags: true);

    public Knowledge PinTraceFlagActive(int flag) => TraceFlagActiveCore(flag, includeStatementFlags: !_environment.IgnoresStatementPins);

    public bool PinHintActive(string hintName) => !_environment.IgnoresStatementPins && StatementHints.UsesHint(EffectiveHints, hintName);

    private Knowledge TraceFlagActiveCore(int flag, bool includeStatementFlags)
    {
        if (includeStatementFlags && !GlobalOnlyOrPreCompileTraceFlags.Contains(flag) && _statementTraceFlags.Contains(flag))
        {
            return Knowledge.Yes;
        }

        if (_environment.GlobalTraceFlags is not { } flags)
        {
            return Knowledge.Unknown;
        }

        return flags.Contains(flag) ? Knowledge.Yes : Knowledge.No;
    }

    public CardinalityEstimator? Estimator => Settle(EstimatorUnder);

    public Knowledge UsesLegacyEstimator => Estimator switch
    {
        CardinalityEstimator.Legacy => Knowledge.Yes,
        null => Knowledge.Unknown,
        _ => Knowledge.No,
    };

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

    private readonly record struct Assumption(bool HotfixTraceFlag, bool ForceLegacyFlagOn, bool ForceNewFlagOn, bool LevelHintDisabled, bool LegacyScoped, bool HotfixScoped);

    private List<Assumption> BuildAssumptions(bool pins)
    {
        IEnumerable<bool> Options(bool statementSupplied, bool? known)
        {
            if (statementSupplied)
            {
                return [true];
            }

            return known is { } value ? [value] : [false, true];
        }

        IEnumerable<bool> GlobalFlag(int flag, bool statementSupplied)
        {
            bool? globalFlag = _environment.GlobalTraceFlags is { } flags ? flags.Contains(flag) : null;
            return Options(statementSupplied, globalFlag);
        }

        var combinations =
            from hotfixTraceFlag in GlobalFlag(GlobalHotfixTraceFlag, _statementTraceFlags.Contains(GlobalHotfixTraceFlag))
            from forceLegacyFlag in GlobalFlag(ForceLegacyTraceFlag, pins && _statementTraceFlags.Contains(ForceLegacyTraceFlag))
            from forceNewFlag in GlobalFlag(ForceNewTraceFlag, pins && _statementTraceFlags.Contains(ForceNewTraceFlag))
            from levelHintDisabled in GlobalFlag(DisableLevelHintTraceFlag, statementSupplied: false)
            from legacyScoped in Options(false, _environment.LegacyCardinalityEstimation)
            from hotfixScoped in Options(false, _environment.QueryOptimizerHotfixes)
            select new Assumption(hotfixTraceFlag, forceLegacyFlag, forceNewFlag, levelHintDisabled, legacyScoped, hotfixScoped);
        return [.. combinations];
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
        CardinalityEstimator? ByLevel()
        {
            if (level is not { } actual)
            {
                return null;
            }

            return actual >= FirstNewEstimatorLevel ? CardinalityEstimator.New : CardinalityEstimator.Legacy;
        }

        if (_forceDefault)
        {
            return ByLevel();
        }

        var legacyRequested = assumption.LegacyScoped || assumption.ForceLegacyFlagOn;
        if (assumption.ForceNewFlagOn)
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
