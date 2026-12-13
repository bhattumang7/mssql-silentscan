using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public abstract class LevelSemanticsVerifier : RuleVerifier<LevelSemanticsFinding>
{
    protected virtual int BoundaryLevel => 130;

    protected virtual string SessionSetup => string.Empty;

    protected override Perturbation Describe(LevelSemanticsFinding finding) =>
        CompatibilityLevelProbe.Describe(finding.DatabaseLevel, finding.Advisory, finding.Expression, BoundaryLevel, SessionSetup);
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

public sealed class XmlExistNullPolarityVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 110;

    public override string RuleId => FindingRuleIds.XmlExistNullPolarityRuleId;
}

public sealed class DbcsSubstringEmptyVsNullVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 110;

    public override string RuleId => FindingRuleIds.DbcsSubstringEmptyVsNullRuleId;
}

public sealed class OpenXmlAliasDecimalScaleVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 110;

    public override string RuleId => FindingRuleIds.OpenXmlAliasDecimalScaleRuleId;
}

public sealed class SoundexAlgorithmChangeVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 110;

    public override string RuleId => FindingRuleIds.SoundexAlgorithmChangeRuleId;
}

public sealed class DateToStringLanguageVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 120;

    protected override string SessionSetup => "SET LANGUAGE German; ";

    public override string RuleId => FindingRuleIds.DateToStringLanguageRuleId;
}

public sealed class MergeActionCollationVerifier : LevelSemanticsVerifier
{
    protected override int BoundaryLevel => 120;

    public override string RuleId => FindingRuleIds.MergeActionCollationRuleId;
}
