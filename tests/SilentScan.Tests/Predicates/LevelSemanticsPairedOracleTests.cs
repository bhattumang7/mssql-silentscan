using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

public abstract class LevelSemanticsPairedOracle : RuleOracle
{
    protected const string Events = "CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL, Tm TIME(7) NOT NULL, F FLOAT NOT NULL, P SMALLMONEY NOT NULL, Q SMALLMONEY NOT NULL);\nGO\n"
        + "INSERT dbo.Events (Id, At, Tm, F, P, Q) VALUES (1, '2020-01-01T00:00:21.600', '23:59:59.9999999', 0.1, 0.0100, 0.0099);\nGO\n";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((LevelSemanticsFinding)finding) with { Expression = "SELECT 0" },
        finding => ((LevelSemanticsFinding)finding) with { Advisory = !((LevelSemanticsFinding)finding).Advisory },
        finding => ((LevelSemanticsFinding)finding) with { DatabaseLevel = null },
    ];

    protected static OracleCase Case(string name, string statement, string setup = "", string? proves = null) => new(name, setup, statement, proves);

    protected const string NullableStyle = "CREATE TABLE dbo.Events (S INT NULL);\nGO\nINSERT dbo.Events (S) VALUES (NULL);\nGO\n";

    protected static readonly OracleCase[] NullStyleFiring =
    [
        Case("null-style-literal", "SELECT CONVERT(INT, '5', NULL) AS V;"),
        Case("try-convert-null-style", "SELECT TRY_CONVERT(INT, '5', NULL) AS V;", proves: "null-style-literal"),
        Case("datetime-to-date", "SELECT CONVERT(DATE, CAST('2020-01-02' AS DATETIME), NULL) AS V;", proves: "null-style-literal"),
        Case("nullable-style-column", "SELECT CONVERT(INT, '5', S) AS V FROM dbo.Events;", NullableStyle),
    ];

    protected static readonly SilentCase[] NullStyleSilent =
    [
        Silent(Case("style-not-null", "SELECT CONVERT(INT, '5', 1) AS V;"), "null-style-literal", "CONVERT(INT, '5', 1)"),
        Silent(Case("character-target", "SELECT CONVERT(VARCHAR(10), 5, NULL) AS V;"), "null-style-literal", "CONVERT(VARCHAR(10), 5, NULL)"),
        Silent(Case("string-to-date-target", "SELECT CONVERT(DATE, '2020-01-02', NULL) AS V;"), "null-style-literal", "CONVERT(DATE, '2020-01-02', NULL)"),
    ];

    protected static SilentCase Silent(OracleCase silent, string partner, string expression) =>
        new(silent, partner, finding => ((LevelSemanticsFinding)finding) with { Expression = expression }, OwnSetup: true);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ConvertNullStyleRuleId)]
public sealed class ConvertNullStyleBelowBoundaryPairedOracleTests : LevelSemanticsPairedOracle
{
    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases => NullStyleFiring;

    protected override IReadOnlyList<SilentCase> SilentCases => NullStyleSilent;
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ConvertNullStyleRuleId)]
public sealed class ConvertNullStyleAtBoundaryPairedOracleTests : LevelSemanticsPairedOracle
{
    protected override int? MinimumCompatibilityLevel => 130;

    protected override IReadOnlyList<OracleCase> FiringCases => NullStyleFiring;

    protected override IReadOnlyList<SilentCase> SilentCases => NullStyleSilent;
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DateTimeEqualityRuleId)]
public sealed class DateTimeComparisonBelowBoundaryPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Table = "CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL);\nGO\nINSERT dbo.Events (Id, At) VALUES (1, '2024-01-01T10:00:00.013');\nGO\n";

    private const string Compared = "datetime-compared-with-finer-type";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Compared, "SELECT Id FROM dbo.Events WHERE At < CAST('2024-01-01T10:00:00.0133333' AS DATETIME2(7));", Table),
        Case("equality-on-the-rounded-value", "SELECT Id FROM dbo.Events WHERE At = CAST('2024-01-01T10:00:00.013' AS DATETIME2(3));", Table, Compared),
    ];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((DateTimeEqualityFinding)finding) with { FinerOperand = "@other" },
        finding => ((DateTimeEqualityFinding)finding) with { Advisory = !((DateTimeEqualityFinding)finding).Advisory },
        finding => ((DateTimeEqualityFinding)finding) with { DatabaseLevel = null },
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        DatetimeSilent(Case("scale-below-milliseconds", "SELECT Id FROM dbo.Events WHERE At < CAST('2024-01-01T10:00:00.01' AS DATETIME2(2));", Table), "CAST('2024-01-01T10:00:00.01' AS DATETIME2(2))"),
        DatetimeSilent(Case("converted-to-datetime", "SELECT Id FROM dbo.Events WHERE At < CAST(CAST('2024-01-01T10:00:00.0133333' AS DATETIME2(7)) AS DATETIME);", Table), "CAST(CAST('2024-01-01T10:00:00.0133333' AS DATETIME2(7)) AS DATETIME)"),
    ];

    private static SilentCase DatetimeSilent(OracleCase silent, string operand) =>
        new(silent, Compared, finding => ((DateTimeEqualityFinding)finding) with { FinerOperand = operand }, OwnSetup: true);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DatetimeSubsecondPartRuleId)]
public sealed class DatetimeSubsecondPartPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Seven = "CREATE TABLE dbo.Events (At DATETIME NOT NULL);\nGO\nINSERT dbo.Events (At) VALUES ('2020-01-01T00:00:00.007');\nGO\n";

    private const string Part = "datepart-subsecond-of-datetime";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Part, "SELECT DATEPART(millisecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)) AS V;"),
        Case("literal-nanoseconds", "SELECT DATEPART(nanosecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)) AS V;", proves: Part),
        Case("column-milliseconds", "SELECT DATEPART(millisecond, At) AS V FROM dbo.Events;", Seven, Part),
        Case("datediff-subsecond-between-datetimes", "SELECT DATEDIFF(millisecond, At, DATEADD(millisecond, 3, At)) AS V FROM dbo.Events;", Seven),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("constant-outside-the-affected-fraction", "SELECT DATEPART(millisecond, CAST('2020-01-01T00:00:00.010' AS DATETIME)) AS V;"), Part, "DATEPART(millisecond, CAST('2020-01-01T00:00:00.010' AS DATETIME))"),
        Silent(Case("datetime2-operand", "SELECT DATEPART(millisecond, CAST(At AS DATETIME2(3))) AS V FROM dbo.Events;", Seven), Part, "DATEPART(millisecond, CAST(At AS DATETIME2(3)))"),
        Silent(Case("unit-above-milliseconds", "SELECT DATEPART(second, At) AS V FROM dbo.Events;", Seven), Part, "DATEPART(second, At)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DatetimeConversionRoundingRuleId)]
public sealed class DatetimeConversionRoundingPairedOracleTests : LevelSemanticsPairedOracle
{
    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case("datetime-to-integer", "SELECT CAST(CAST('2020-01-01T11:59:59.997' AS DATETIME) AS INT) AS V;"),
        Case("datetime-to-exact-numeric", "SELECT CAST(At AS DECIMAL(18, 4)) AS V FROM dbo.Events;", Events),
        Case("time-to-datetime-near-midnight", "SELECT CAST(Tm AS DATETIME2(0)) AS V FROM dbo.Events;", Events),
        Case("time-to-smalldatetime", "SELECT CAST(Tm AS SMALLDATETIME) AS V FROM dbo.Events;", Events, "time-to-datetime-near-midnight"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("constant-outside-the-affected-window", "SELECT CAST(CAST('2020-01-01T12:00:00.000' AS DATETIME) AS INT) AS V;"), "datetime-to-integer", "CAST(CAST('2020-01-01T12:00:00.000' AS DATETIME) AS INT)"),
        Silent(Case("narrow-decimal-target", "SELECT CAST(At AS DECIMAL(18, 2)) AS V FROM dbo.Events;", Events), "datetime-to-exact-numeric", "CAST(At AS DECIMAL(18, 2))"),
        Silent(Case("time-scale-covered", "SELECT CAST(Tm AS DATETIME2(7)) AS V FROM dbo.Events;", Events), "time-to-datetime-near-midnight", "CAST(Tm AS DATETIME2(7))"),
        Silent(Case("smalldatetime-source", "SELECT CAST(CAST(At AS SMALLDATETIME) AS INT) AS V FROM dbo.Events;", Events), "datetime-to-integer", "CAST(CAST(At AS SMALLDATETIME) AS INT)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.FloatToDecimalDigitsRuleId)]
public sealed class FloatToDecimalDigitsPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Wide = "float-to-wide-decimal";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Wide, "SELECT CAST(F AS DECIMAL(38, 20)) AS V FROM dbo.Events;", Events),
        Case("convert-wide-decimal", "SELECT CONVERT(DECIMAL(38, 17), F) AS V FROM dbo.Events;", Events, Wide),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("narrow-decimal-target", "SELECT CAST(F AS DECIMAL(10, 2)) AS V FROM dbo.Events;", Events), Wide, "CAST(F AS DECIMAL(10, 2))"),
        Silent(Case("exact-numeric-source", "SELECT CAST(CAST(F AS DECIMAL(10, 2)) AS DECIMAL(38, 20)) AS V FROM dbo.Events;", Events), Wide, "CAST(CAST(F AS DECIMAL(10, 2)) AS DECIMAL(38, 20))"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SmallmoneyProductSignRuleId)]
public sealed class SmallmoneyProductSignPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Product = "smallmoney-times-smallmoney";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Product, "SELECT P * Q AS V FROM dbo.Events;", Events),
        Case("constants", "SELECT CAST(0.0100 AS SMALLMONEY) * CAST(0.0099 AS SMALLMONEY) AS V;", proves: Product),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("money-operand", "SELECT CAST(P AS MONEY) * Q AS V FROM dbo.Events;", Events), Product, "CAST(P AS MONEY) * Q"),
        Silent(Case("constant-product-outside-the-window", "SELECT CAST(0.0100 AS SMALLMONEY) * CAST(0.0010 AS SMALLMONEY) AS V;"), "constants", "CAST(0.0100 AS SMALLMONEY) * CAST(0.0010 AS SMALLMONEY)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.BigintRoundLengthRuleId)]
public sealed class BigintRoundLengthPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Long = "bigint-rounded-to-length-minus-20-or-lower";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Long, "SELECT ROUND(CAST(5 AS BIGINT), -20) AS V;"),
        Case("length-minus-25", "SELECT ROUND(CAST(5 AS BIGINT), -25) AS V;", proves: Long),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("length-above-minus-20", "SELECT ROUND(CAST(5 AS BIGINT), -19) AS V;"), Long, "ROUND(CAST(5 AS BIGINT), -19)"),
        Silent(Case("integer-operand", "SELECT ROUND(CAST(5 AS INT), -20) AS V;"), Long, "ROUND(CAST(5 AS INT), -20)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.StringBitSignOrSpaceRuleId)]
public sealed class StringBitSignOrSpacePairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Signed = "constant-with-sign-or-leading-space";

    protected override int? MaximumCompatibilityLevel => 120;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Signed, "SELECT CAST('-1' AS BIT) AS V;"),
        Case("leading-space", "SELECT CAST(' 1' AS BIT) AS V;", proves: Signed),
        Case("lone-sign", "SELECT CONVERT(BIT, '-') AS V;", proves: Signed),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("constant-without-sign-or-leading-space", "SELECT CAST('1' AS BIT) AS V;"), Signed, "CAST('1' AS BIT)"),
        Silent(Case("trailing-spaces-only", "SELECT CAST('1 ' AS BIT) AS V;"), Signed, "CAST('1 ' AS BIT)"),
    ];
}
