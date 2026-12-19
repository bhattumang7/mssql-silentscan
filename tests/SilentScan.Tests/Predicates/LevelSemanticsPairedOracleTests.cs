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
        Case("sqlvariant-to-int", "SELECT CONVERT(INT, CAST('42' AS SQL_VARIANT), NULL) AS V;", proves: "null-style-literal"),
        Case("datetimeoffset-to-binary", "SELECT CONVERT(BINARY(11), CAST('2024-01-01 00:00:00 +00:00' AS DATETIMEOFFSET(7)), NULL) AS V;", proves: "null-style-literal"),
    ];

    protected static readonly SilentCase[] NullStyleSilent =
    [
        Silent(Case("style-not-null", "SELECT CONVERT(INT, '5', 1) AS V;"), "null-style-literal", "CONVERT(INT, '5', 1)"),
        Silent(Case("character-target", "SELECT CONVERT(VARCHAR(10), 5, NULL) AS V;"), "null-style-literal", "CONVERT(VARCHAR(10), 5, NULL)"),
        Silent(Case("string-to-date-target", "SELECT CONVERT(DATE, '2020-01-02', NULL) AS V;"), "null-style-literal", "CONVERT(DATE, '2020-01-02', NULL)"),
        Silent(Case("max-string-to-numeric-target", "SELECT CONVERT(INT, CAST('5' AS VARCHAR(MAX)), NULL) AS V;"), "null-style-literal", "CONVERT(INT, CAST('5' AS VARCHAR(MAX)), NULL)"),
        Silent(Case("sqlvariant-to-varchar", "SELECT CONVERT(VARCHAR(10), CAST('x' AS SQL_VARIANT), NULL) AS V;", proves: "character-target"), "null-style-literal", "CONVERT(VARCHAR(10), CAST('x' AS SQL_VARIANT), NULL)"),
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
        Case("numeric-to-datetime-fraction", "SELECT CAST(CAST(0.0000001 AS FLOAT) AS DATETIME) AS V;"),
        Case("decimal-literal-to-datetime", "SELECT CAST(45000.1 AS DATETIME) AS V;", proves: "numeric-to-datetime-fraction"),
        Case("decimal-column-to-datetime", "SELECT CAST(D AS DATETIME) AS V FROM dbo.Measures;", Measures, "numeric-to-datetime-fraction"),
        Case("float-column-to-datetime", "SELECT CONVERT(DATETIME, F) AS V FROM dbo.Measures;", Measures, "numeric-to-datetime-fraction"),
        Case("money-column-to-datetime", "SELECT CAST(M AS DATETIME) AS V FROM dbo.Measures;", Measures, "numeric-to-datetime-fraction"),
        Case("decimal-added-to-datetime", "SELECT At + D AS V FROM dbo.Measures;", Measures, "numeric-to-datetime-fraction"),
        Case("float-subtracted-from-datetime", "SELECT At - F AS V FROM dbo.Measures;", Measures, "numeric-to-datetime-fraction"),
        Case("half-minute-constant-to-smalldatetime", "SELECT CAST(0.590625 AS SMALLDATETIME) AS V;", proves: "numeric-to-datetime-fraction"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("constant-outside-the-affected-window", "SELECT CAST(CAST('2020-01-01T12:00:00.000' AS DATETIME) AS INT) AS V;"), "datetime-to-integer", "CAST(CAST('2020-01-01T12:00:00.000' AS DATETIME) AS INT)"),
        Silent(Case("narrow-decimal-target", "SELECT CAST(At AS DECIMAL(18, 2)) AS V FROM dbo.Events;", Events), "datetime-to-exact-numeric", "CAST(At AS DECIMAL(18, 2))"),
        Silent(Case("time-scale-covered", "SELECT CAST(Tm AS DATETIME2(7)) AS V FROM dbo.Events;", Events), "time-to-datetime-near-midnight", "CAST(Tm AS DATETIME2(7))"),
        Silent(Case("smalldatetime-source", "SELECT CAST(CAST(At AS SMALLDATETIME) AS INT) AS V FROM dbo.Events;", Events), "datetime-to-integer", "CAST(CAST(At AS SMALLDATETIME) AS INT)"),
        Silent(Case("numeric-constant-converts-identically", "SELECT CAST(CAST(0.5 AS FLOAT) AS DATETIME) AS V;"), "numeric-to-datetime-fraction", "CAST(CAST(0.5 AS FLOAT) AS DATETIME)"),
        Silent(Case("whole-number-numeric-source", "SELECT CAST(W AS DATETIME) AS V FROM dbo.Measures;", Measures), "numeric-to-datetime-fraction", "CAST(W AS DATETIME)"),
        Silent(Case("smalldatetime-target-for-data", "SELECT CAST(D AS SMALLDATETIME) AS V FROM dbo.Measures;", Measures), "numeric-to-datetime-fraction", "CAST(D AS SMALLDATETIME)"),
    ];

    private const string Measures = "CREATE TABLE dbo.Measures (D DECIMAL(12, 1) NOT NULL, F FLOAT NOT NULL, M MONEY NOT NULL, W DECIMAL(10, 0) NOT NULL, At DATETIME NOT NULL);\nGO\n"
        + "INSERT dbo.Measures (D, F, M, W, At) VALUES (45000.1, 45000.1, 45000.1, 45000, '2020-01-01T00:00:00');\nGO\n";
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

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.XmlExistNullPolarityRuleId)]
public sealed class XmlExistNullPolarityPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "nullable-xml-negative-exist";

    private const string Docs = "CREATE TABLE dbo.Docs (Id INT NOT NULL, Payload XML NULL, NonNullPayload XML NOT NULL);\nGO\n"
        + "INSERT dbo.Docs (Id, Payload, NonNullPayload) VALUES (1, N'<a/>', N'<a/>'), (2, N'<b/>', N'<b/>'), (3, NULL, N'<c/>');\nGO\n";

    protected override int? MaximumCompatibilityLevel => 100;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "SELECT COUNT(*) AS C FROM dbo.Docs WHERE Payload.exist('/a') = 0;", Docs),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("non-nullable-xml", "SELECT COUNT(*) AS C FROM dbo.Docs WHERE NonNullPayload.exist('/a') = 0;", Docs), Condition, "NonNullPayload.exist('/a') = 0"),
        Silent(Case("positive-exist", "SELECT COUNT(*) AS C FROM dbo.Docs WHERE Payload.exist('/a') = 1;", Docs), Condition, "Payload.exist('/a') = 1"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DbcsSubstringEmptyVsNullRuleId)]
public sealed class DbcsSubstringEmptyVsNullPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "dbcs-varchar-substring";

    private const string Strings = "CREATE TABLE dbo.Items (DbcsName VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL, LatinName VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);\nGO\n"
        + "INSERT dbo.Items (DbcsName, LatinName) VALUES (N'\u3042\u3044', 'abc');\nGO\n";

    protected override int? MaximumCompatibilityLevel => 100;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "SELECT SUBSTRING(DbcsName, 3, 2) AS V FROM dbo.Items;", Strings),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("single-byte-or-nvarchar", "SELECT SUBSTRING(LatinName, 5, 2) AS V FROM dbo.Items;", Strings), Condition, "SUBSTRING(LatinName, 5, 2)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OpenXmlAliasDecimalScaleRuleId)]
public sealed class OpenXmlAliasDecimalScalePairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "openxml-alias-decimal-column";

    private const string AliasSetup = "CREATE TYPE dbo.MoneyAmount FROM DECIMAL(18, 4);\nGO\n";

    protected override int? MaximumCompatibilityLevel => 100;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "EXEC sp_executesql N'DECLARE @h INT; EXEC sp_xml_preparedocument @h OUTPUT, N''<r Amt=\"12.3456\"/>''; SELECT Amt FROM OPENXML(@h, ''/r'', 1) WITH (Amt dbo.MoneyAmount); EXEC sp_xml_removedocument @h;';", AliasSetup),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("builtin-decimal-column", "EXEC sp_executesql N'DECLARE @h INT; EXEC sp_xml_preparedocument @h OUTPUT, N''<r Amt=\"12.3456\"/>''; SELECT Amt FROM OPENXML(@h, ''/r'', 1) WITH (Amt DECIMAL(18, 4)); EXEC sp_xml_removedocument @h;';"), Condition, "Amt DECIMAL(18, 4)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SoundexAlgorithmChangeRuleId)]
public sealed class SoundexAlgorithmChangePairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "constant-soundex-differs";

    protected override int? MaximumCompatibilityLevel => 100;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "SELECT SOUNDEX('ASHCRAFT') AS V;"),
        Case("pfister", "SELECT SOUNDEX('Pfister') AS V;", proves: Condition),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("constant-soundex-matches", "SELECT SOUNDEX('ashcraft') AS V;"), Condition, "SOUNDEX('ashcraft')"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DateToStringLanguageRuleId)]
public sealed class DateToStringLanguagePairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "date-to-string-month-style";

    protected override int? MaximumCompatibilityLevel => 110;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "SELECT CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATE), 106) AS V;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("numeric-only-style", "SELECT CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATE), 23) AS V;"), Condition, "CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATE), 23)"),
        Silent(Case("datetime-or-datetime2-source", "SELECT CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATETIME), 106) AS V;"), Condition, "CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATETIME), 106)"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.MergeActionCollationRuleId)]
public sealed class MergeActionCollationPairedOracleTests : LevelSemanticsPairedOracle
{
    private const string Condition = "merge-action-different-collations";

    private const string MergeSetup = "DATABASE COLLATE SQL_Latin1_General_CP1_CS_AS WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS;\nGO\n"
        + "CREATE TABLE dbo.Target (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);\n"
        + "CREATE TABLE dbo.Source (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);\n"
        + "INSERT dbo.Target (Id, Val) VALUES (1, 10);\n"
        + "INSERT dbo.Source (Id, Val) VALUES (1, 20);\nGO\n";

    private const string MatchingSetup = "CREATE TABLE dbo.Target (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);\n"
        + "CREATE TABLE dbo.Source (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);\n"
        + "INSERT dbo.Target (Id, Val) VALUES (1, 10);\n"
        + "INSERT dbo.Source (Id, Val) VALUES (1, 20);\nGO\n";

    protected override int? MaximumCompatibilityLevel => 110;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Condition, "MERGE dbo.Target AS t USING dbo.Source AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET t.Val = s.Val OUTPUT SQL_VARIANT_PROPERTY($action, 'Collation');", MergeSetup),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent(Case("matching-collations", "MERGE dbo.Target AS t USING dbo.Source AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET t.Val = s.Val OUTPUT $action;", MatchingSetup), Condition, "OUTPUT $action"),
    ];
}
