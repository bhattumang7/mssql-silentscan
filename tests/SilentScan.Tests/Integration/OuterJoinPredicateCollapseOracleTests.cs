using Microsoft.Data.SqlClient;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OuterJoinPredicateCollapseRuleId)]
public sealed class OuterJoinPredicateCollapseOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Parent
        (
            Id   INT NOT NULL PRIMARY KEY,
            Flag INT NULL
        );
        GO
        CREATE TABLE dbo.Child
        (
            Id       INT NOT NULL PRIMARY KEY,
            ParentId INT NULL,
            Status   VARCHAR(10) NULL,
            Amount   INT NULL
        );
        GO
        CREATE TABLE dbo.Extra
        (
            Id      INT NOT NULL PRIMARY KEY,
            ChildId INT NULL
        );
        GO
        CREATE PROCEDURE dbo.P_LeftJoinUnguardedFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinNonNullSideNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE p.Id > 0;
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinGuardedOrIsNullNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X' OR c.Status IS NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinPredicateInSubsequentOnClauseNoFire AS
        BEGIN
            SELECT p.Id
            FROM dbo.Parent p
            LEFT JOIN dbo.Child c ON c.ParentId = p.Id
            LEFT JOIN dbo.Extra e ON e.ChildId = c.Id AND c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_RightJoinUnguardedFires AS
        BEGIN
            SELECT p.Id FROM dbo.Child c RIGHT JOIN dbo.Parent p ON c.ParentId = p.Id WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_FullOuterJoinOneSidedNoFire AS
        BEGIN
            SELECT p.Id, c.Id FROM dbo.Parent p FULL OUTER JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_FullOuterJoinBothSidesFires AS
        BEGIN
            SELECT p.Id, c.Id FROM dbo.Parent p FULL OUTER JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X' AND p.Id > 0;
        END
        GO
        CREATE PROCEDURE dbo.P_FullOuterJoinBothSidesInnerEquivalent AS
        BEGIN
            SELECT p.Id, c.Id FROM dbo.Parent p INNER JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X' AND p.Id > 0;
        END
        GO
        CREATE PROCEDURE dbo.P_InnerJoinNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p INNER JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_IsNullWrappedNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE ISNULL(c.Status, 'X') = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_IsNotNullFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_InPredicateFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IN ('X', 'Y');
        END
        GO
        CREATE PROCEDURE dbo.P_BetweenFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Amount BETWEEN 1 AND 10;
        END
        GO
        CREATE PROCEDURE dbo.P_LikeFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status LIKE 'X%';
        END
        GO
        CREATE PROCEDURE dbo.P_UpdateFromFires AS
        BEGIN
            UPDATE p SET p.Flag = 1
            FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id
            WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_DeleteFromFires AS
        BEGIN
            DELETE p
            FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id
            WHERE c.Status = 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinIsDistinctFromNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS DISTINCT FROM 'Y';
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinIsNotDistinctFromNullNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM NULL;
        END
        GO
        CREATE TABLE dbo.Ref (Id INT NOT NULL PRIMARY KEY, Label VARCHAR(10) NOT NULL);
        GO
        CREATE TABLE dbo.Total (Id INT NOT NULL PRIMARY KEY, RefId INT NOT NULL CONSTRAINT FK_Total_Ref FOREIGN KEY REFERENCES dbo.Ref (Id));
        GO
        CREATE TABLE dbo.NullableFk (Id INT NOT NULL PRIMARY KEY, RefId INT NULL CONSTRAINT FK_NullableFk_Ref FOREIGN KEY REFERENCES dbo.Ref (Id));
        GO
        CREATE TABLE dbo.Unchecked (Id INT NOT NULL PRIMARY KEY, RefId INT NOT NULL);
        GO
        INSERT INTO dbo.Ref (Id, Label) VALUES (1, 'A'), (2, 'B');
        INSERT INTO dbo.Total (Id, RefId) VALUES (1, 1), (2, 2), (3, 2);
        INSERT INTO dbo.NullableFk (Id, RefId) VALUES (1, 1), (2, NULL);
        INSERT INTO dbo.Unchecked (Id, RefId) VALUES (1, 1), (2, 99);
        ALTER TABLE dbo.Unchecked WITH NOCHECK ADD CONSTRAINT FK_Unchecked_Ref FOREIGN KEY (RefId) REFERENCES dbo.Ref (Id);
        GO
        CREATE PROCEDURE dbo.P_TotalForeignKeyJoinNoFire AS
        BEGIN
            SELECT t.Id FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId WHERE r.Label = 'A';
        END
        GO
        CREATE PROCEDURE dbo.P_TotalForeignKeyRightJoinNoFire AS
        BEGIN
            SELECT t.Id FROM dbo.Ref r RIGHT JOIN dbo.Total t ON t.RefId = r.Id WHERE r.Label IS NOT NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_NullableForeignKeyJoinFires AS
        BEGIN
            SELECT t.Id FROM dbo.NullableFk t LEFT JOIN dbo.Ref r ON r.Id = t.RefId WHERE r.Label IS NOT NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_UntrustedForeignKeyJoinFires AS
        BEGIN
            SELECT t.Id FROM dbo.Unchecked t LEFT JOIN dbo.Ref r ON r.Id = t.RefId WHERE r.Label IS NOT NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_TotalForeignKeyJoinWithExtraConditionFires AS
        BEGIN
            SELECT t.Id FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId AND r.Label = 'A' WHERE r.Label IS NOT NULL;
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinIsNotDistinctFromLiteralFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM 'X';
        END
        GO
        CREATE PROCEDURE dbo.P_LeftJoinIsNotDistinctFromVariableNoFire @s VARCHAR(10) AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM @s;
        END
        GO
        CREATE PROCEDURE dbo.P_ArithmeticOperandFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Amount + 1 = 6;
        END
        GO
        CREATE PROCEDURE dbo.P_NegatedComparisonFires AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE NOT (c.Amount = 1);
        END
        GO
        CREATE PROCEDURE dbo.P_FunctionWrappedNoFire AS
        BEGIN
            SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE LEN(c.Status) > 0;
        END
        GO
        INSERT INTO dbo.Parent (Id, Flag) VALUES (1, NULL), (2, NULL);
        INSERT INTO dbo.Child (Id, ParentId, Status, Amount) VALUES (1, 1, 'X', 5), (2, NULL, 'X', 7);
        GO
        """;

    private async Task<IReadOnlyList<OuterJoinPredicateCollapseFinding>> ScanAsync()
    {
        var connectionString = Options.BuildConnectionString(DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var moduleResult = await new LiveModuleReader(connectionString).ReadAsync();

        var findings = new List<OuterJoinPredicateCollapseFinding>();
        foreach (var module in moduleResult.Modules)
        {
            var parseResult = SqlScriptParser.ParseText(module.QualifiedName, module.Definition, module.UsesQuotedIdentifier, catalog.CompatibilityLevel);
            findings.AddRange(OuterJoinPredicateCollapseScanner.Scan(parseResult, catalog));
        }

        return findings;
    }

    private async Task<IReadOnlyList<OuterJoinPredicateCollapseFinding>> FindingsForAsync(string procedureNameFragment)
    {
        var findings = await ScanAsync();
        return [.. findings.Where(f => f.SourcePath.Contains(procedureNameFragment, StringComparison.OrdinalIgnoreCase))];
    }

    [Fact]
    public async Task LeftJoinUnguardedPredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_LeftJoinUnguardedFires");

        var finding = Assert.Single(findings);
        Assert.Equal(OuterJoinPredicateCollapseKind.LeftOuterJoin, finding.Kind);
        Assert.Equal("Status", finding.ColumnName);
        Assert.Contains("Child", finding.NullSupplyingTableQualifiedName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LeftJoinPredicateOnNonNullSide_DoesNotFire()
    {
        var findings = await FindingsForAsync("P_LeftJoinNonNullSideNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task LeftJoinPredicateGuardedByOrIsNull_DoesNotFire()
    {
        var findings = await FindingsForAsync("P_LeftJoinGuardedOrIsNullNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task PredicateInSubsequentJoinsOnClause_DoesNotFire()
    {
        var findings = await FindingsForAsync("P_LeftJoinPredicateInSubsequentOnClauseNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task RightJoinUnguardedPredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_RightJoinUnguardedFires");

        var finding = Assert.Single(findings);
        Assert.Equal(OuterJoinPredicateCollapseKind.RightOuterJoin, finding.Kind);
        Assert.Contains("Child", finding.NullSupplyingTableQualifiedName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FullOuterJoinPredicateRejectingBothSides_Fires()
    {
        var findings = await FindingsForAsync("P_FullOuterJoinBothSidesFires");

        Assert.NotEmpty(findings);
        Assert.All(findings, f => Assert.Equal(OuterJoinPredicateCollapseKind.FullOuterJoin, f.Kind));
    }

    [Fact]
    public async Task FullOuterJoinPredicateRejectingOneSideOnly_DoesNotFire()
    {
        var findings = await FindingsForAsync("P_FullOuterJoinOneSidedNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task FullOuterJoinRejectingBothSides_RealExecutionEqualsTheInnerJoin_OneSidedControlKeepsTheOrphanRow()
    {
        var bothSides = await RowsAsync("EXEC dbo.P_FullOuterJoinBothSidesFires;");
        var innerEquivalent = await RowsAsync("EXEC dbo.P_FullOuterJoinBothSidesInnerEquivalent;");
        var oneSided = await RowsAsync("EXEC dbo.P_FullOuterJoinOneSidedNoFire;");

        Assert.Equal(innerEquivalent.Count, bothSides.Count);
        Assert.Single(bothSides);
        Assert.Equal(2, oneSided.Count);
    }

    [Fact]
    public async Task InnerJoinPredicate_NeverFires()
    {
        var findings = await FindingsForAsync("P_InnerJoinNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task IsNullWrappedNullSupplyingColumn_DoesNotFire()
    {
        var findings = await FindingsForAsync("P_IsNullWrappedNoFire");

        Assert.Empty(findings);
    }

    [Fact]
    public async Task InPredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_InPredicateFires");

        Assert.Single(findings);
    }

    [Fact]
    public async Task BetweenPredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_BetweenFires");

        Assert.Single(findings);
    }

    [Fact]
    public async Task IsNotNullPredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_IsNotNullFires");

        Assert.Single(findings);
    }

    [Fact]
    public async Task IsNotNullOnNullSuppliedColumn_ReturnsExactlyTheInnerJoinRows_IsNullControlKeepsUnmatchedRows()
    {
        await ExecuteAsync("DELETE FROM dbo.Child; DELETE FROM dbo.Parent; INSERT INTO dbo.Parent (Id, Flag) VALUES (1, 0), (2, 0), (3, 0); INSERT INTO dbo.Child (Id, ParentId, Status, Amount) VALUES (10, 1, 'A', 1);");

        var leftIsNotNull = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT NULL;");
        var inner = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p INNER JOIN dbo.Child c ON c.ParentId = p.Id;");
        var leftPlain = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id;");
        var leftIsNull = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NULL;");

        Assert.Equal(inner, leftIsNotNull);
        Assert.Equal(1, leftIsNotNull);
        Assert.Equal(3, leftPlain);
        Assert.Equal(2, leftIsNull);
    }

    [Fact]
    public async Task LikePredicateOnNullSupplyingSide_Fires()
    {
        var findings = await FindingsForAsync("P_LikeFires");

        Assert.Single(findings);
    }

    [Theory]
    [InlineData("P_TotalForeignKeyJoinNoFire")]
    [InlineData("P_TotalForeignKeyRightJoinNoFire")]
    public async Task JoinThroughATrustedNonNullForeignKey_DoesNotFire_BecauseEveryPreservedRowHasAMatch(string procedure)
    {
        var findings = await FindingsForAsync(procedure);
        var plain = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId;");
        var rejecting = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId WHERE r.Label IS NOT NULL;");

        Assert.Empty(findings);
        Assert.Equal(plain, rejecting);
    }

    [Theory]
    [InlineData("P_NullableForeignKeyJoinFires", "NullableFk")]
    [InlineData("P_UntrustedForeignKeyJoinFires", "Unchecked")]
    public async Task JoinThroughAForeignKeyThatDoesNotGuaranteeAMatch_Fires_BecauseTheUnmatchedRowIsDropped(string procedure, string table)
    {
        var findings = await FindingsForAsync(procedure);
        var plain = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{table} t LEFT JOIN dbo.Ref r ON r.Id = t.RefId;");
        var rejecting = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{table} t LEFT JOIN dbo.Ref r ON r.Id = t.RefId WHERE r.Label IS NOT NULL;");

        Assert.Single(findings);
        Assert.Equal(plain - 1, rejecting);
    }

    [Fact]
    public async Task ForeignKeyJoinWithAnExtraOnCondition_Fires_BecauseTheMatchCanBeRestricted()
    {
        var findings = await FindingsForAsync("P_TotalForeignKeyJoinWithExtraConditionFires");
        var plain = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId AND r.Label = 'A';");
        var rejecting = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Total t LEFT JOIN dbo.Ref r ON r.Id = t.RefId AND r.Label = 'A' WHERE r.Label IS NOT NULL;");

        Assert.Single(findings);
        Assert.True(rejecting < plain);
    }

    [Fact]
    public async Task IsNotDistinctFromNonNullLiteralOnNullSuppliedColumn_Fires_AndReturnsTheInnerJoinRows()
    {
        var findings = await FindingsForAsync("P_LeftJoinIsNotDistinctFromLiteralFires");
        var left = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM 'X';");
        var inner = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p INNER JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM 'X';");
        var unmatchedKept = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS DISTINCT FROM 'X';");

        Assert.Single(findings);
        Assert.Equal(inner, left);
        Assert.Equal(1, left);
        Assert.Equal(1, unmatchedKept);
    }

    [Fact]
    public async Task IsNotDistinctFromVariableOnNullSuppliedColumn_DoesNotFire_BecauseTheVariableCanBeNull()
    {
        var findings = await FindingsForAsync("P_LeftJoinIsNotDistinctFromVariableNoFire");
        var matchesUnmatchedRows = await ScalarAsync<int>("DECLARE @s VARCHAR(10) = NULL; SELECT COUNT(*) FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE c.Status IS NOT DISTINCT FROM @s;");

        Assert.Empty(findings);
        Assert.Equal(1, matchesUnmatchedRows);
    }

    [Fact]
    public async Task UpdateFromWithUnguardedPredicate_Fires()
    {
        var findings = await FindingsForAsync("P_UpdateFromFires");

        Assert.Single(findings);
    }

    [Fact]
    public async Task DeleteFromWithUnguardedPredicate_Fires()
    {
        var findings = await FindingsForAsync("P_DeleteFromFires");

        Assert.Single(findings);
    }

    [Theory]
    [InlineData("P_LeftJoinIsDistinctFromNoFire")]
    [InlineData("P_LeftJoinIsNotDistinctFromNullNoFire")]
    public async Task NullSafeDistinctnessPredicateOnNullSupplyingSide_DoesNotFire_BecauseTheUnmatchedRowSurvives(string procedure)
    {
        Assert.Empty(await FindingsForAsync(procedure));

        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"EXEC dbo.{procedure};", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<int>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt32(0));
        }

        Assert.Contains(2, ids);
    }

    [Fact]
    public async Task UnguardedPredicate_RealExecutionDropsTheUnmatchedParentRow_GuardedControlKeepsIt()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();

        await using var unguardedCommand = new SqlCommand("EXEC dbo.P_LeftJoinUnguardedFires;", connection);
        await using var unguardedReader = await unguardedCommand.ExecuteReaderAsync();
        var unguardedIds = new List<int>();
        while (await unguardedReader.ReadAsync())
        {
            unguardedIds.Add(unguardedReader.GetInt32(0));
        }

        await unguardedReader.DisposeAsync();

        await using var guardedCommand = new SqlCommand("EXEC dbo.P_LeftJoinGuardedOrIsNullNoFire;", connection);
        await using var guardedReader = await guardedCommand.ExecuteReaderAsync();
        var guardedIds = new List<int>();
        while (await guardedReader.ReadAsync())
        {
            guardedIds.Add(guardedReader.GetInt32(0));
        }

        Assert.Equal([1], unguardedIds);
        Assert.Equal([1, 2], guardedIds.OrderBy(id => id));
    }

    [Theory]
    [InlineData("P_ArithmeticOperandFires", 1)]
    [InlineData("P_NegatedComparisonFires", 1)]
    [InlineData("P_FunctionWrappedNoFire", 0)]
    public async Task WrappedOperand_FiresExactlyWhereTheEngineCollapsesTheOuterJoin(string procedure, int expectedFindings)
    {
        Assert.Equal(expectedFindings, (await FindingsForAsync(procedure)).Count);
    }

    [Theory]
    [InlineData("c.Amount + 1 = 6", "Inner Join")]
    [InlineData("NOT (c.Amount = 1)", "Inner Join")]
    [InlineData("LEN(c.Status) > 0", "Left Outer Join")]
    public async Task WrappedOperand_PlanShowsWhetherTheEngineCollapsedTheOuterJoin(string predicate, string expectedLogicalOp)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        await using var query = new SqlCommand($"SELECT p.Id FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.ParentId = p.Id WHERE {predicate};", connection);
        var plan = (string)(await query.ExecuteScalarAsync())!;

        Assert.Contains($"LogicalOp=\"{expectedLogicalOp}\"", plan, StringComparison.Ordinal);
    }
}
