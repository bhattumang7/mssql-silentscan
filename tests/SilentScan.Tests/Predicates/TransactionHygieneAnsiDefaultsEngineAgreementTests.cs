using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class TransactionHygieneAnsiDefaultsFixture : ScannedDatabaseFixture
{
    private const string Ddl = """
        CREATE TABLE dbo.T1 (Id INT IDENTITY NOT NULL PRIMARY KEY);
        GO
        CREATE PROCEDURE dbo.Setter AS BEGIN SET ANSI_DEFAULTS ON; DECLARE @unused INT = 1; END
        GO
        """;

    protected override string Script => Ddl + "\n" + string.Concat(TransactionHygieneAnsiDefaultsEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Sets} INSERT INTO dbo.T1 DEFAULT VALUES; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TransactionHygieneImplicitTransactionUnresolvedOnSomePathRuleId)]
public sealed class TransactionHygieneAnsiDefaultsEngineAgreementTests(TransactionHygieneAnsiDefaultsFixture fixture) : IClassFixture<TransactionHygieneAnsiDefaultsFixture>
{
    internal sealed record SetCase(string Name, string Sets, bool LeavesTransactionOpen, bool Reported)
    {
        public string Procedure => "Case_" + Name;
    }

    internal static readonly SetCase[] Cases =
    [
        new("ImplicitTransactionsOnThenAnsiDefaultsOff", "SET IMPLICIT_TRANSACTIONS ON; SET ANSI_DEFAULTS OFF;", false, false),
        new("ImplicitTransactionsOnAlone", "SET IMPLICIT_TRANSACTIONS ON;", true, true),
        new("AnsiDefaultsOnAlone", "SET ANSI_DEFAULTS ON;", true, true),
        new("NoSet", string.Empty, false, false),
        new("AnsiDefaultsOnThenImplicitTransactionsOff", "SET ANSI_DEFAULTS ON; SET IMPLICIT_TRANSACTIONS OFF;", false, false),
        new("CombinedListOn", "SET ANSI_DEFAULTS, IMPLICIT_TRANSACTIONS ON;", true, true),
        new("CombinedListOffAfterOn", "SET IMPLICIT_TRANSACTIONS ON; SET IMPLICIT_TRANSACTIONS, ANSI_DEFAULTS OFF;", false, false),
        new("CombinedListOffOfBothAfterAnsiDefaultsOn", "SET ANSI_DEFAULTS ON; SET ANSI_DEFAULTS, IMPLICIT_TRANSACTIONS OFF;", false, false),
        new("AnsiDefaultsOffThenImplicitTransactionsOn", "SET ANSI_DEFAULTS OFF; SET IMPLICIT_TRANSACTIONS ON;", true, true),
        new("AnsiDefaultsOnThenAnsiDefaultsOff", "SET ANSI_DEFAULTS ON; SET ANSI_DEFAULTS OFF;", false, false),
        new("AnsiDefaultsOnThenUnrelatedOption", "SET ANSI_DEFAULTS ON; SET NOCOUNT ON;", true, true),
        new("AnsiDefaultsOnBothBranches", "IF @@SPID > 0 SET ANSI_DEFAULTS ON; ELSE SET ANSI_DEFAULTS ON;", true, true),
        new("AnsiDefaultsOnInOneBranch", "IF @@SPID > 0 SET ANSI_DEFAULTS ON;", true, false),
        new("AnsiDefaultsOnInABranchNotTaken", "IF @@SPID < 0 SET ANSI_DEFAULTS ON;", false, false),
        new("AnsiDefaultsOffInAnOffBranchNotTaken", "SET IMPLICIT_TRANSACTIONS ON; IF @@SPID < 0 SET ANSI_DEFAULTS OFF;", true, false),
        new("AnsiDefaultsOffInABranchTaken", "SET IMPLICIT_TRANSACTIONS ON; IF @@SPID > 0 SET ANSI_DEFAULTS OFF;", false, false),
        new("AnsiDefaultsOnInACalledProcedure", "EXEC dbo.Setter;", false, false),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var setCase in Cases)
        {
            data.Add(setCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheLeftOpenTransactionExactlyWhereTheEngineLeavesOneOnBothServers(string name)
    {
        var setCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            var transactionCount = await TransactionCountAfterProcedureAsync(server, setCase);
            Assert.True(
                setCase.LeavesTransactionOpen == transactionCount > 0,
                $"{name} on {server.Label}: the engine left @@TRANCOUNT {transactionCount}, expected an open transaction={setCase.LeavesTransactionOpen}.");
        }

        foreach (var server in fixture.Servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<TransactionHygieneFinding>()
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, setCase.Procedure))
                .ToList();
            Assert.True(setCase.Reported == findings.Count > 0, $"{name}: the scanner reported {findings.Count} finding(s), expected reported={setCase.Reported}.");
            Assert.All(findings, f => Assert.Equal(TransactionHygieneFindingKind.ImplicitTransactionUnresolvedOnSomePath, f.Kind));
            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == FindingRuleIds.TransactionHygieneImplicitTransactionUnresolvedOnSomePathRuleId);
            Assert.Equal(setCase.Reported, published.Any(m => ScannedDatabaseFixture.NamesProcedure(m, setCase.Procedure)));
        }
    }

    private static async Task<int> TransactionCountAfterProcedureAsync(ScannedServer server, SetCase setCase)
    {
        await using var connection = server.Connect();
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            $"EXEC dbo.{setCase.Procedure}; DECLARE @open INT = @@TRANCOUNT; WHILE @@TRANCOUNT > 0 ROLLBACK TRANSACTION; SELECT @open;", connection)
        {
            CommandTimeout = 60,
        };
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
