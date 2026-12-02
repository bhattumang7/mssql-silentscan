using JoinCase = SilentScan.Tests.Predicates.PartialCompositeForeignKeyWrappedPairEngineAgreementTests.JoinCase;

namespace SilentScan.Tests.Predicates;

public abstract class PartialCompositeForeignKeyOperandCollationFixture : ScannedDatabaseFixture
{
    private const string Ddl = """
        CREATE TABLE dbo.RefSql (a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT PK_RefSql PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChSql (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            bn NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT FK_ChSql_RefSql FOREIGN KEY (a, b) REFERENCES dbo.RefSql (a, b));
        GO
        CREATE TABLE dbo.RefWin (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, CONSTRAINT PK_RefWin PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChWin (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL,
            bn NVARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, CONSTRAINT FK_ChWin_RefWin FOREIGN KEY (a, b) REFERENCES dbo.RefWin (a, b));
        GO
        INSERT INTO dbo.RefSql (a, b) VALUES (1, 'ss'), (1, CHAR(223)), (1, 'a');
        INSERT INTO dbo.ChSql (id, a, b, bn) VALUES (1, 1, 'ss', N'ss');
        INSERT INTO dbo.RefWin (a, b) VALUES (1, 'ss'), (1, 'a'), (1, 'ab');
        INSERT INTO dbo.ChWin (id, a, b, bn) VALUES (1, 1, 'ss', N'ss');
        GO

        """;

    internal abstract IReadOnlyList<PartialCompositeForeignKeyOperandCollationCase> Cases { get; }

    protected override string Script => Ddl + string.Concat(Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Join.Procedure} {c.Parameters} AS BEGIN {c.ProcedureBody} END\nGO\n"));
}

internal sealed record PartialCompositeForeignKeyOperandCollationCase(JoinCase Join, string Parameters, string ProcedureBody);

public sealed class OperandCollationInASqlCollationDatabaseFixture : PartialCompositeForeignKeyOperandCollationFixture
{
    protected override string? Collation => "SQL_Latin1_General_CP1_CI_AS";

    internal override IReadOnlyList<PartialCompositeForeignKeyOperandCollationCase> Cases => PartialCompositeForeignKeyOperandCollationCases.Build();
}

public sealed class OperandCollationInAWindowsCollationDatabaseFixture : PartialCompositeForeignKeyOperandCollationFixture
{
    protected override string? Collation => "Latin1_General_100_CI_AS";

    internal override IReadOnlyList<PartialCompositeForeignKeyOperandCollationCase> Cases => PartialCompositeForeignKeyOperandCollationCases.Build();
}

internal static class PartialCompositeForeignKeyOperandCollationCases
{
    private sealed record Operand(string Name, string Expression, bool MergesUnderASqlCollation, string Declaration = "", string Parameter = "");

    private static readonly Operand[] Operands =
    [
        new("UnicodeVariable", "@n", true, "DECLARE @n NVARCHAR(10) = N'ss'; "),
        new("UnicodeParameter", "@n", true, "DECLARE @n NVARCHAR(10) = N'ss'; ", "@n NVARCHAR(10)"),
        new("VarcharVariable", "@s", false, "DECLARE @s VARCHAR(10) = 'ss'; "),
        new("VarcharParameter", "@s", false, "DECLARE @s VARCHAR(10) = 'ss'; ", "@s VARCHAR(10)"),
        new("UnicodeLiteral", "N'ss'", true),
        new("VarcharLiteral", "'ss'", false),
        new("CastLiteralToUnicode", "CAST('ss' AS NVARCHAR(10))", true),
        new("CastChildToUnicode", "CAST(c.b AS NVARCHAR(10))", true),
        new("CoalesceChildAndUnicodeLiteral", "COALESCE(c.b, N'x')", true),
        new("ConcatChildAndUnicodeLiteral", "CONCAT(c.b, N'')", true),
        new("CastVariableToUnicode", "CAST(@s AS NVARCHAR(10))", true, "DECLARE @s VARCHAR(10) = 'ss'; "),
        new("ConcatLiteralsToUnicode", "CONCAT(N's', N's')", true),
        new("ReplaceOnUnicodeChild", "REPLACE(c.bn, N'zz', N'zz')", true),
        new("ChildPlusUnicodeLiteral", "c.b + N''", true),
        new("IsNullKeepsTheVarcharType", "ISNULL(c.b, N'x')", false),
        new("UpperOfVarcharChild", "UPPER(c.b)", false),
    ];

    public static IReadOnlyList<string> Names { get; } =
        [.. Operands.SelectMany(o => new[] { "Sql" + o.Name, "Win" + o.Name })];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Names)
        {
            data.Add(name);
        }

        return data;
    }

    public static IReadOnlyList<PartialCompositeForeignKeyOperandCollationCase> Build() =>
        [.. Operands.SelectMany(o => new[] { Case("Sql", o), Case("Win", o) })];

    private static PartialCompositeForeignKeyOperandCollationCase Case(string key, Operand operand)
    {
        var fansOut = key == "Sql" && operand.MergesUnderASqlCollation;
        var from = $"dbo.Ch{key} c JOIN dbo.Ref{key} p ON c.a = p.a AND {operand.Expression} = p.b";
        var join = new JoinCase(key + operand.Name, from, null, "c.id", fansOut, fansOut, null, "*", operand.Declaration);
        var body = operand.Parameter.Length == 0 ? join.ModuleStatement : $"SELECT {join.Key} FROM {from};";
        return new PartialCompositeForeignKeyOperandCollationCase(join, operand.Parameter, body);
    }
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyOperandCollationSqlDefaultEngineAgreementTests(OperandCollationInASqlCollationDatabaseFixture fixture)
    : IClassFixture<OperandCollationInASqlCollationDatabaseFixture>
{
    public static TheoryData<string> CaseNames() => PartialCompositeForeignKeyOperandCollationCases.CaseNames();

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerReportsExactlyTheOperandsThatFanOutWhenTheDatabaseDefaultIsASqlCollationOnBothServers(string name) =>
        PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(fixture.Cases.Single(c => c.Join.Name == name).Join, fixture.Servers);
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyOperandCollationWindowsDefaultEngineAgreementTests(OperandCollationInAWindowsCollationDatabaseFixture fixture)
    : IClassFixture<OperandCollationInAWindowsCollationDatabaseFixture>
{
    public static TheoryData<string> CaseNames() => PartialCompositeForeignKeyOperandCollationCases.CaseNames();

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerReportsExactlyTheOperandsThatFanOutWhenTheDatabaseDefaultIsAWindowsCollationOnBothServers(string name) =>
        PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(fixture.Cases.Single(c => c.Join.Name == name).Join, fixture.Servers);
}
