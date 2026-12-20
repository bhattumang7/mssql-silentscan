using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.MstvfFixedEstimateRuleId)]
public sealed class MstvfFixedEstimatePairedOracleTests : RuleOracle
{
    private const string Condition = "mstvf-fixed-estimate";

    private const string Setup = """
        CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
        GO
        INSERT INTO dbo.Orders (Id) SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
        GO
        CREATE FUNCTION dbo.GetIds()
        RETURNS @t TABLE (Id INT NOT NULL)
        AS
        BEGIN
            INSERT INTO @t (Id) SELECT Id FROM dbo.Orders;
            RETURN;
        END;
        GO

        """;

    protected override int? MaximumCompatibilityLevel => 130;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Condition, $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds() g ON g.Id = o.Id; END;", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("interleaved-execution-active", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds() g ON g.Id = o.Id OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
    ];
}

internal static class MstvfArgumentCases
{
    public const string ArgumentCondition = "mstvf-argument-not-compile-time-evaluable";

    public const string SniffingCondition = "mstvf-parameter-sniffing-disabled";

    public const string EvaluableCondition = "mstvf-argument-evaluable";

    private const string Setup = """
        CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
        GO
        INSERT INTO dbo.Orders (Id, K) SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_columns;
        GO
        CREATE FUNCTION dbo.GetIds(@n INT)
        RETURNS @t TABLE (Id INT NOT NULL)
        AS
        BEGIN
            INSERT INTO @t (Id) SELECT TOP (@n) Id FROM dbo.Orders ORDER BY Id;
            RETURN;
        END;
        GO
        CREATE FUNCTION dbo.NotInlined(@n INT)
        RETURNS INT
        WITH INLINE = OFF
        AS
        BEGIN
            RETURN @n;
        END;
        GO

        """;

    public static IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing" },
    ];

    public static OracleCase Case(string name, string statement, string execute = "EXEC dbo.P;", string signature = "", string? proves = null) =>
        new(name, $"{Setup}CREATE PROCEDURE dbo.P {signature}\nAS\nBEGIN\n    {statement}\nEND;", execute, proves);

    public static OracleCase Subquery() =>
        Case(ArgumentCondition, "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds((SELECT 150)) g ON g.Id = o.Id;");
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.MstvfFixedEstimateRuleId)]
public sealed class MstvfFixedEstimateArgumentPairedOracleTests : RuleOracle
{
    protected override int? MinimumCompatibilityLevel => 140;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations => MstvfArgumentCases.ClaimMutations;

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        MstvfArgumentCases.Subquery(),
        MstvfArgumentCases.Case("outer-column-argument", "SELECT o.Id FROM dbo.Orders o CROSS APPLY dbo.GetIds(o.K + 149) g;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("not-inlined-udf-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(ABS(dbo.NotInlined(150))) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("runtime-global-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(ABS(@@TRANCOUNT) + 150) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("new-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CAST(NEWID() AS VARCHAR(40))) - 36) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("original-login-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(ORIGINAL_LOGIN()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("request-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + CAST(CURRENT_REQUEST_ID() AS INT) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("host-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(HOST_ID()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("timezone-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CURRENT_TIMEZONE()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("row-count-big-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + CAST(ROWCOUNT_BIG() AS INT) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("host-name-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(HOST_NAME()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-number-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_NUMBER(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-message-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_MESSAGE(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-line-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_LINE(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-procedure-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_PROCEDURE(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-severity-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_SEVERITY(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("error-state-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(ERROR_STATE(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("scope-identity-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CONCAT(SCOPE_IDENTITY(), 'x')) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("xact-state-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + XACT_STATE() * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("transaction-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + CAST(CURRENT_TRANSACTION_ID() AS INT) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("database-name-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(ORIGINAL_DB_NAME()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("max-precision-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@@MAX_PRECISION + 112) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("version-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(@@VERSION) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case("timezone-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(CURRENT_TIMEZONE_ID()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case(
            "optimize-for-variable-argument",
            "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@p) g ON g.Id = o.Id OPTION (OPTIMIZE FOR (@p = 3));",
            "EXEC dbo.P @p = 150;",
            "@p INT",
            MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case(
            "optimize-for-unknown-variable-argument",
            "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@p) g ON g.Id = o.Id OPTION (OPTIMIZE FOR UNKNOWN);",
            "EXEC dbo.P @p = 150;",
            "@p INT",
            MstvfArgumentCases.ArgumentCondition),
        MstvfArgumentCases.Case(
            MstvfArgumentCases.SniffingCondition,
            "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150) g ON g.Id = o.Id OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'));"),
        MstvfArgumentCases.Case(
            "querytraceon-4136",
            "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150) g ON g.Id = o.Id OPTION (QUERYTRACEON 4136);",
            proves: MstvfArgumentCases.SniffingCondition),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(MstvfArgumentCases.Case("literal-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), MstvfArgumentCases.ArgumentCondition, OwnSetup: true),
        new(MstvfArgumentCases.Case("uncorrelated-apply-argument", "SELECT o.Id FROM dbo.Orders o CROSS APPLY dbo.GetIds(150) g;", proves: MstvfArgumentCases.EvaluableCondition), "outer-column-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("folded-current-time-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + DATEDIFF(DAY, GETDATE(), GETDATE())) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "new-id-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("rand-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + CAST(RAND() * 0 AS INT)) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "new-id-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("database-id-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + DB_ID() * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "new-id-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("user-name-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + LEN(USER_NAME()) * 0) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "new-id-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("utc-time-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150 + DATEDIFF(DAY, SYSUTCDATETIME(), SYSUTCDATETIME())) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "new-id-argument", OwnSetup: true),
        new(MstvfArgumentCases.Case("folded-global-argument", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@@DATEFIRST + 143) g ON g.Id = o.Id;", proves: MstvfArgumentCases.EvaluableCondition), "runtime-global-argument", OwnSetup: true),
        new(
            MstvfArgumentCases.Case(
                "variable-argument",
                "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@p) g ON g.Id = o.Id;",
                "EXEC dbo.P @p = 150;",
                "@p INT",
                MstvfArgumentCases.EvaluableCondition),
            "optimize-for-variable-argument",
            OwnSetup: true),
        new(
            MstvfArgumentCases.Case(
                "optimize-for-other-variable",
                "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(@p) g ON g.Id = o.Id WHERE o.K = @q OPTION (OPTIMIZE FOR (@q = 3));",
                "EXEC dbo.P @p = 150, @q = 1;",
                "@p INT, @q INT",
                MstvfArgumentCases.EvaluableCondition),
            "optimize-for-variable-argument",
            OwnSetup: true),
        new(MstvfArgumentCases.Case("sniffing-left-on", "SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds(150) g ON g.Id = o.Id OPTION (RECOMPILE);", proves: MstvfArgumentCases.EvaluableCondition), MstvfArgumentCases.SniffingCondition, OwnSetup: true),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SpatialSridFilterBelow140RuleId)]
public sealed class SpatialSridFilterBelow140PairedOracleTests : RuleOracle
{
    private const string Condition = "spatial-srid-below-140";

    private const string Setup = """
        CREATE TABLE dbo.Shapes (Id INT NOT NULL PRIMARY KEY, Geo GEOMETRY NOT NULL);
        GO
        CREATE SPATIAL INDEX IX_Shapes_Geo ON dbo.Shapes (Geo) WITH (BOUNDING_BOX = (0, 0, 100, 100));
        GO
        INSERT INTO dbo.Shapes (Id, Geo)
        SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), GEOMETRY::Point(10, 10, 0)
        FROM sys.all_columns;
        GO

        """;

    protected override int? MaximumCompatibilityLevel => 130;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing.Geo" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Condition, $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Shapes WITH (INDEX(IX_Shapes_Geo)) WHERE Geo.STIntersects(GEOMETRY::Point(10, 10, 0)) = 1; END;", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("spatial-srid-at-140-or-hotfix", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Shapes WITH (INDEX(IX_Shapes_Geo)) WHERE Geo.STIntersects(GEOMETRY::Point(10, 10, 0)) = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OrIndexUnionLimitBelow160RuleId)]
public sealed class OrIndexUnionLimitBelow160PairedOracleTests : RuleOracle
{
    private const string Condition = "or-arms-65-to-100-below-160";

    private static readonly string Arms70 = string.Join(" OR ", Enumerable.Range(1, 70).Select(i => i % 2 == 0 ? $"A = {i}" : $"B = {i}"));

    private static readonly string Arms64 = string.Join(" OR ", Enumerable.Range(1, 64).Select(i => i % 2 == 0 ? $"A = {i}" : $"B = {i}"));

    private const string Setup = """
        CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x', INDEX IX_A (A), INDEX IX_B (B));
        INSERT INTO dbo.Items (Id, A, B)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
        FROM sys.all_columns a CROSS JOIN sys.all_columns b;
        GO

        """;

    private const string NarrowSetup = """
        CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, INDEX IX_A (A), INDEX IX_B (B));
        INSERT INTO dbo.Items (Id, A, B)
        SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
        FROM sys.all_columns;
        GO

        """;

    protected override int? MaximumCompatibilityLevel => 150;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Condition, $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Items WHERE {Arms70}; END;", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("or-arms-within-64", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Items WHERE {Arms64}; END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
        new(new("or-arms-with-named-indexes", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Items WITH (INDEX(IX_A, IX_B)) WHERE {Arms70}; END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
        new(new("or-arms-beyond-twice-the-data-pages", $"{NarrowSetup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Items WHERE {Arms70}; END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.NcciWideDmlBelow140RuleId)]
public sealed class NcciWideDmlBelow140PairedOracleTests : RuleOracle
{
    private const string Condition = "ncci-dml-below-140";

    private const string Setup = """
        CREATE TABLE dbo.Fact (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        INSERT INTO dbo.Fact (Id, Val)
        SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1
        FROM sys.all_columns;
        CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_Fact ON dbo.Fact (Val);
        GO

        """;

    protected override int? MaximumCompatibilityLevel => 130;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Condition, $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN UPDATE dbo.Fact SET Val = Val + 1 WHERE Id <= 500; END;", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("ncci-dml-at-140", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN UPDATE dbo.Fact SET Val = Val + 1 WHERE Id = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;"), Condition, OwnSetup: true),
    ];
}
