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
        new(new("interleaved-execution-active", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds() g ON g.Id = o.Id OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;", Condition), "dbo.GetIds"),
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
        new(new("spatial-srid-at-140-or-hotfix", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Shapes WITH (INDEX(IX_Shapes_Geo)) WHERE Geo.STIntersects(GEOMETRY::Point(10, 10, 0)) = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;", Condition), "dbo.Shapes.Geo"),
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
        GO
        INSERT INTO dbo.Items (Id, A, B)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
        FROM sys.all_columns a CROSS JOIN sys.all_columns b;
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
        new(new("or-arms-within-64", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN SELECT Id FROM dbo.Items WHERE {Arms64}; END;", "EXEC dbo.P;", Condition), "dbo.Items"),
    ];
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.NcciWideDmlBelow140RuleId)]
public sealed class NcciWideDmlBelow140PairedOracleTests : RuleOracle
{
    private const string Condition = "ncci-dml-below-140";

    private const string Setup = """
        CREATE TABLE dbo.Fact (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        GO
        CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_Fact ON dbo.Fact (Val);
        GO
        INSERT INTO dbo.Fact (Id, Val)
        SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1
        FROM sys.all_columns;
        GO
        """;

    protected override int? MaximumCompatibilityLevel => 130;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((CompatibilityPerformanceFinding)finding) with { TargetName = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Condition, $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN UPDATE dbo.Fact SET Val = Val + 1 WHERE Id = 1; END;", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("ncci-dml-at-140", $"{Setup}CREATE PROCEDURE dbo.P AS BEGIN UPDATE dbo.Fact SET Val = Val + 1 WHERE Id = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140')); END;", "EXEC dbo.P;", Condition), "dbo.Fact"),
    ];
}
