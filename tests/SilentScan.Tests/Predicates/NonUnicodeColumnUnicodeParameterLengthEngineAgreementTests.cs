using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public abstract class NonUnicodeColumnUnicodeParameterLengthEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record LengthCase(string Name, string Column, string Operand, bool Seekable, string Declaration = "")
    {
        public string Body(string select) =>
            (Declaration.Length > 0 ? $"DECLARE {Declaration}; " : string.Empty) + select + " FROM dbo.W WHERE "
            + (Name.EndsWith("_Reversed", StringComparison.Ordinal) ? $"{Operand} = {Column};" : $"{Column} = {Operand};");
    }

    private static readonly int[] ColumnLengths = [5, 50, 100, 200];

    private static readonly int[] ParameterLengths = [1, 3, 10, 100];

    private static readonly LengthCase[] Cases =
    [
        new("Windows_Varchar20_Nvarchar10", "Wv", "@p", true, "@p NVARCHAR(10) = N'1234'"),
        new("Windows_Varchar20_Nvarchar19", "Wv", "@p", true, "@p NVARCHAR(19) = N'1234'"),
        new("Windows_Varchar20_Nvarchar20", "Wv", "@p", true, "@p NVARCHAR(20) = N'1234'"),
        new("Windows_Varchar20_Nvarchar21", "Wv", "@p", true, "@p NVARCHAR(21) = N'1234'"),
        new("Windows_Varchar20_Nvarchar4000", "Wv", "@p", true, "@p NVARCHAR(4000) = N'1234'"),
        new("Windows_Varchar20_NvarcharMax", "Wv", "@p", true, "@p NVARCHAR(MAX) = N'1234'"),
        new("Windows_Varchar20_Nchar10", "Wv", "@p", true, "@p NCHAR(10) = N'1234'"),
        new("Windows_Varchar20_Nchar20", "Wv", "@p", true, "@p NCHAR(20) = N'1234'"),
        new("Windows_Varchar20_Nvarchar10_Reversed", "Wv", "@p", true, "@p NVARCHAR(10) = N'1234'"),
        new("Windows_Char20_Nvarchar10", "Wc", "@p", true, "@p NVARCHAR(10) = N'1234'"),
        new("Windows_Char20_Nvarchar20", "Wc", "@p", true, "@p NVARCHAR(20) = N'1234'"),
        new("Windows_Varchar20_ShortLiteral", "Wv", "N'1234'", true),
        new("Windows_Varchar20_LongLiteral", "Wv", "N'123456789012345678901234567890'", true),
        new("Sql_Varchar20_Nvarchar4000", "Sv", "@p", false, "@p NVARCHAR(4000) = N'1234'"),
        new("Sql_Varchar20_Nvarchar10", "Sv", "@p", false, "@p NVARCHAR(10) = N'1234'"),
        .. MatrixCases(),
    ];

    private static IEnumerable<LengthCase> MatrixCases() =>
        from columnLength in ColumnLengths
        from parameterLength in ParameterLengths
        select new LengthCase(
            $"Windows_Varchar{columnLength}_Nvarchar{parameterLength}", $"W{columnLength}", "@p", true, $"@p NVARCHAR({parameterLength}) = N'1234'");

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.W (
            Id INT NOT NULL PRIMARY KEY,
            Wv VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL,
            Wc CHAR(20) COLLATE Latin1_General_CI_AS NOT NULL,
            Sv VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            W5 VARCHAR(5) COLLATE Latin1_General_CI_AS NOT NULL,
            W50 VARCHAR(50) COLLATE Latin1_General_CI_AS NOT NULL,
            W100 VARCHAR(100) COLLATE Latin1_General_CI_AS NOT NULL,
            W200 VARCHAR(200) COLLATE Latin1_General_CI_AS NOT NULL,
            Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.W (Id, Wv, Wc, Sv, W5, W50, W100, W200)
        SELECT TOP (60000) n, CAST(n AS VARCHAR(20)), CAST(n AS VARCHAR(20)), CAST(n AS VARCHAR(20)),
            CAST(n AS VARCHAR(5)), CAST(n AS VARCHAR(50)), CAST(n AS VARCHAR(100)), CAST(n AS VARCHAR(200))
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        GO
        CREATE INDEX IX_W_Wv ON dbo.W (Wv);
        CREATE INDEX IX_W_Wc ON dbo.W (Wc);
        CREATE INDEX IX_W_Sv ON dbo.W (Sv);
        CREATE INDEX IX_W_W5 ON dbo.W (W5);
        CREATE INDEX IX_W_W50 ON dbo.W (W50);
        CREATE INDEX IX_W_W100 ON dbo.W (W100);
        CREATE INDEX IX_W_W200 ON dbo.W (W200);
        GO

        """
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.{c.Name} AS BEGIN {c.Body("SELECT Id")} END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerForcesAScanExactlyWhereTheEngineCannotSeekThroughTheConversion(string name)
    {
        var lengthCase = Cases.Single(c => c.Name == name);
        var column = lengthCase.Column;

        var plan = await PlanInSessionAsync(string.Empty, lengthCase.Body("SELECT Id"));
        var seeks = ShowPlan.SeekedColumns(plan, "W").Contains(column);
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var forcesScan = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TypedPredicateFinding>()
            .Any(f => f.Verdict == Verdict.ScanForced && f.SourcePath == $"dbo.{name}");

        var forcedSeekError = await SqlErrorNumberAsync(lengthCase.Body("SELECT Id").Replace(" FROM dbo.W WHERE", " FROM dbo.W WITH (FORCESEEK) WHERE", StringComparison.Ordinal));

        Assert.Equal(lengthCase.Seekable ? null : NoPlanBecauseOfHints, forcedSeekError);
        Assert.Equal(lengthCase.Seekable, seeks);
        Assert.Equal(!lengthCase.Seekable, forcesScan);
    }
}

public sealed class NonUnicodeColumnUnicodeParameterLengthOnDockerTests : NonUnicodeColumnUnicodeParameterLengthEngineAgreementTests
{
}

public sealed class NonUnicodeColumnUnicodeParameterLengthOnLatestTests : NonUnicodeColumnUnicodeParameterLengthEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
