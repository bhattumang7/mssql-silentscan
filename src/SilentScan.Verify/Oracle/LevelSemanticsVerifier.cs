using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public abstract class LevelSemanticsVerifier : RuleVerifier<LevelSemanticsFinding>
{
    protected override Perturbation Describe(LevelSemanticsFinding finding) =>
        CompatibilityLevelProbe.Describe(finding.DatabaseLevel, finding.Advisory, finding.Expression);
}

public sealed class ConvertNullStyleVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.ConvertNullStyleRuleId;
}

public sealed class DatetimeSubsecondPartVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.DatetimeSubsecondPartRuleId;
}

public sealed class DatetimeConversionRoundingVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.DatetimeConversionRoundingRuleId;
}

public sealed class FloatToDecimalDigitsVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.FloatToDecimalDigitsRuleId;
}

public sealed class SmallmoneyProductSignVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.SmallmoneyProductSignRuleId;
}

public sealed class BigintRoundLengthVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.BigintRoundLengthRuleId;
}

public sealed class StringBitSignOrSpaceVerifier : LevelSemanticsVerifier
{
    public override string RuleId => FindingRuleIds.StringBitSignOrSpaceRuleId;
}
