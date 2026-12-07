using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1PartitionEliminationLostRuleId)]
public sealed class PartitionEliminationLostPairedOracleTests : RuleOracle
{
    private const string FunctionWrapped = "function-wrapped-partitioning-column";

    private const string ArithmeticWrapped = "arithmetic-on-partitioning-column";

    private const string DateFunctionWrapped = "date-function-on-partitioning-column";

    private const string ConversionWrapped = "conversion-of-partitioning-column";

    private const string ImplicitConversion = "implicit-conversion-of-partitioning-column";

    private const string Disjunction = "wrapper-in-a-disjunction-of-the-partitioning-column";

    private const string Setup = """
        CREATE PARTITION FUNCTION PfRight (INT) AS RANGE RIGHT FOR VALUES (10, 20, 30);
        GO
        CREATE PARTITION SCHEME PsRight AS PARTITION PfRight ALL TO ([PRIMARY]);
        GO
        CREATE PARTITION FUNCTION PfDate (DATETIME) AS RANGE RIGHT FOR VALUES ('20200101', '20210101', '20220101');
        GO
        CREATE PARTITION SCHEME PsDate AS PARTITION PfDate ALL TO ([PRIMARY]);
        GO
        CREATE TABLE dbo.R (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (K);
        CREATE CLUSTERED INDEX CX_R ON dbo.R (K) ON PsRight (K);
        CREATE TABLE dbo.O (P INT NOT NULL, K INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsRight (P);
        CREATE CLUSTERED INDEX CX_O ON dbo.O (P) ON PsRight (P);
        CREATE TABLE dbo.U (K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE CLUSTERED INDEX CX_U ON dbo.U (K);
        CREATE TABLE dbo.DT (D DATETIME NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x') ON PsDate (D);
        CREATE CLUSTERED INDEX CX_DT ON dbo.DT (D) ON PsDate (D);
        GO
        INSERT INTO dbo.R (K, V) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 40, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 7 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.O (P, K) SELECT K, V FROM dbo.R;
        INSERT INTO dbo.U (K, V) SELECT K, V FROM dbo.R;
        INSERT INTO dbo.DT (D, V) SELECT DATEADD(DAY, K * 36, '20190601'), V FROM dbo.R;
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "V" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(FunctionWrapped, Setup, "SELECT V FROM dbo.R WHERE ABS(K) = 15;"),
        new(ArithmeticWrapped, Setup, "SELECT V FROM dbo.R WHERE K * 1 BETWEEN 12 AND 18;"),
        new(DateFunctionWrapped, Setup, "SELECT V FROM dbo.DT WHERE DATEADD(DAY, 1, D) >= '20210101';"),
        new(ConversionWrapped, Setup, "SELECT V FROM dbo.R WHERE CAST(K AS VARCHAR(10)) = '15';"),
        new(ImplicitConversion, Setup, "SELECT V FROM dbo.R WHERE K = CAST(@@SPID AS BIGINT);"),
        new(Disjunction, Setup, "SELECT V FROM dbo.R WHERE ABS(K) = 15 OR ABS(K) = 25;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("bare-predicate-beside-the-wrapper", Setup, "SELECT V FROM dbo.R WHERE ABS(K) = 15 AND K = 15;"), FunctionWrapped),
        new(new("not-equal-comparison", Setup, "SELECT V FROM dbo.R WHERE ABS(K) <> 15;"), FunctionWrapped),
        new(new("disjunct-on-another-column", Setup, "SELECT V FROM dbo.R WHERE ABS(K) = 15 OR V = 2;"), FunctionWrapped),
        new(new("wrapper-compared-with-a-column", Setup, "SELECT V FROM dbo.R WHERE ABS(K) = V;"), FunctionWrapped),
        new(new("negated-comparison", Setup, "SELECT V FROM dbo.R WHERE NOT (ABS(K) = 15);"), FunctionWrapped),
        new(new("column-is-not-the-partitioning-column", Setup, "SELECT P FROM dbo.O WHERE ABS(K) = 15;"), FunctionWrapped, OnTable("dbo.O")),
        new(new("bare-predicate-beside-the-conversion", Setup, "SELECT V FROM dbo.R WHERE K = CAST(@@SPID AS BIGINT) AND K = 15;"), ImplicitConversion),
        new(new("conversion-to-the-column-type", Setup, "SELECT V FROM dbo.R WHERE K = CAST(@@SPID AS INT);"), ImplicitConversion, OperandText("CAST(@@SPID AS INT)")),
        new(new("disjunction-with-different-wrappers", Setup, "SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K + 0 = 25;"), Disjunction),
        new(new("table-is-not-partitioned", Setup, "SELECT V FROM dbo.U WHERE ABS(K) = 15;"), FunctionWrapped, OnTable("dbo.U")),
    ];

    private static Func<IFinding, IFinding> OperandText(string operand) =>
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = operand };

    private static Func<IFinding, IFinding> OnTable(string table) =>
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = table };
}
