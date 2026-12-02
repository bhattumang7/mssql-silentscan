using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class DirectionalPlanVerifierTests : OracleTestFixture
{
    private const string Source = "dbo.P";

    protected override string Ddl => """
        CREATE TABLE dbo.Wide (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Name VARCHAR(40) NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Wide_AB ON dbo.Wide (A, B);
        GO
        CREATE TABLE dbo.Maxed (Id INT NOT NULL PRIMARY KEY, Body VARCHAR(MAX) NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        GO
        CREATE TABLE dbo.Lean (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Lean_K ON dbo.Lean (K);
        GO
        CREATE TABLE dbo.Nulls (Id INT NOT NULL PRIMARY KEY, V INT NOT NULL, W INT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Nulls_W ON dbo.Nulls (W);
        GO
        INSERT INTO dbo.Wide (Id, A, B, Name)
        SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 50,
               ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), CONCAT('n', ROW_NUMBER() OVER (ORDER BY (SELECT NULL)))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.Maxed (Id, Body) SELECT Id, Name FROM dbo.Wide;
        INSERT INTO dbo.Lean (Id, K, V) SELECT Id, A, B FROM dbo.Wide;
        INSERT INTO dbo.Nulls (Id, V, W) SELECT Id, B, B FROM dbo.Wide;
        GO
        """;

    private Task<EngineVerification> VerifyAsync<TFinding>(RuleVerifier<TFinding> verifier, TFinding finding, string statement)
        where TFinding : class, IFinding =>
        verifier.VerifyAsync(Options, DatabaseName, finding, statement);

    private static void AssertRefuted(EngineVerification result) =>
        Assert.True(result.Verdict == EngineVerdict.Refuted, $"{result.Verdict}: {result.Detail}");

    [Fact]
    public async Task CompositeIndexLeadingColumn_APlanThatOnlyScansTheNewIndex_DoesNotConfirmALostSeek()
    {
        var finding = new CompositeIndexLeadingColumnFinding("dbo.Wide", "IX_Wide_AB", ["A", "B"], "B", 2, Source, 1, 1);

        AssertRefuted(await VerifyAsync(new CompositeIndexLeadingColumnVerifier(), finding, "SELECT B FROM dbo.Wide;"));
    }

    [Fact]
    public async Task SecurityPredicateIndex_APlanThatOnlyScansTheNewIndex_DoesNotConfirmALostSeek()
    {
        var finding = new SecurityPredicateIndexFinding("dbo.Policy", "dbo.Wide", "dbo.Predicate", ["B"], Source, 1);

        AssertRefuted(await VerifyAsync(new SecurityPredicateIndexVerifier(), finding, "SELECT B FROM dbo.Wide;"));
    }

    [Fact]
    public async Task UnindexedForeignKey_APlanThatOnlyScansTheNewIndex_DoesNotConfirmALostSeek()
    {
        var finding = new IndexDesignFinding(IndexDesignFindingKind.UnindexedForeignKey, "dbo.Wide", null, "fk", Source, 1, ColumnNames: ["B"]);

        AssertRefuted(await VerifyAsync(new UnindexedForeignKeyVerifier(), finding, "SELECT B FROM dbo.Wide;"));
    }

    [Fact]
    public async Task TemporalHistoryIndexGap_APlanThatOnlyScansTheNewIndex_DoesNotConfirmALostSeek()
    {
        var finding = new TemporalTableHistoryIndexGapFinding("dbo.Current", "dbo.Wide", "IX", ["B"], Source, 1);

        AssertRefuted(await VerifyAsync(new TemporalHistoryIndexGapVerifier(), finding, "SELECT B FROM dbo.Wide;"));
    }

    [Fact]
    public async Task ComputedColumn_APlanThatOnlyScansTheNewIndex_DoesNotConfirmALostSeek()
    {
        var finding = new SargabilityFinding(
            SargabilityFindingKind.CaseFoldOnColumn, "Name", null, Source, 1, 1,
            TableQualifiedName: "dbo.Wide", PredicateFragmentText: "UPPER(Name)");

        AssertRefuted(await VerifyAsync(new Tier1CaseFoldVerifier(), finding, "SELECT UPPER(Name) FROM dbo.Wide;"));
    }

    [Fact]
    public async Task MaxTypedColumn_APlanThatNeverSoughtTheColumn_DoesNotConfirmALostSeek()
    {
        var finding = new MaxTypedColumnFinding("dbo.Maxed", "Body", "VARCHAR(MAX)", Source, 1);

        AssertRefuted(await VerifyAsync(new MaxTypedColumnVerifier(), finding, "SELECT Body FROM dbo.Maxed;"));
    }

    [Fact]
    public async Task KeyLookupProne_APlanThatNeverLookedUpAKey_DoesNotConfirmALookup()
    {
        var finding = new IndexCoverageFinding(
            IndexCoverageFindingKind.KeyLookupProneIndex, "dbo.Lean", "IX_Lean_K", ["K"], [], ["V"], Source, 1, 1);

        AssertRefuted(await VerifyAsync(new KeyLookupProneVerifier(), finding, "SELECT V FROM dbo.Lean;"));
    }

    [Fact]
    public async Task NotNullContradiction_AStatementThatAlreadyReadTheTable_DoesNotConfirmAFoldedPredicate()
    {
        var finding = new CheckConstraintPredicateContradictionFinding(
            CheckConstraintPredicateContradictionKind.NotNullConstraint, "dbo.Nulls", "V", null, Source, 1, 1);

        AssertRefuted(await VerifyAsync(new NotNullPredicateContradictionVerifier(), finding, "SELECT COUNT(V) FROM dbo.Nulls;"));
    }

    [Fact]
    public async Task HintedIndex_AHintedIndexThatTheStatementSeeks_DoesNotConfirmAForcedScan()
    {
        await ExecuteAsync("CREATE PROCEDURE dbo.Hinted AS SELECT Id, Pad FROM dbo.Wide WITH (INDEX(IX_Wide_AB)) WHERE A = 3;");
        var finding = new IndexHintFinding(
            IndexHintFindingKind.HintedIndexNotSeekable, "dbo.Wide", "IX_Wide_AB", "A", "dbo.Hinted", 1, 1);

        AssertRefuted(await VerifyAsync(new HintedIndexVerifier(), finding, "EXEC dbo.Hinted;"));
    }

    [Fact]
    public async Task CatchAll_ARecompiledPlanThatOnlyScansAnotherIndex_DoesNotConfirmALostSeek()
    {
        await ExecuteAsync("CREATE PROCEDURE dbo.CatchAll AS BEGIN DECLARE @v INT = NULL; SELECT W FROM dbo.Nulls WHERE (@v IS NULL OR V = @v); END");
        var finding = new CatchAllPredicateFinding("dbo.Nulls", "V", false, "@v", "dbo.CatchAll", 1, 1);

        AssertRefuted(await VerifyAsync(new CatchAllPredicateVerifier(), finding, "EXEC dbo.CatchAll;"));
    }

    [Fact]
    public async Task CountStar_ARewriteThatStillCountsEveryRow_DoesNotConfirmTheClaim()
    {
        await ExecuteAsync("CREATE PROCEDURE dbo.Counting AS BEGIN DECLARE @n INT; SELECT @n = COUNT(*) FROM dbo.Wide; IF @n > 1 PRINT 'many'; END");
        var finding = new QueryAntiPatternFinding(
            QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, "dbo.Counting", 1, 1, "@n > 1");

        AssertRefuted(await VerifyAsync(new CountStarExistenceVerifier(), finding, "EXEC dbo.Counting;"));
    }

    [Fact]
    public async Task AnsiNullsOff_ARestoredSettingThatOnlyEmptiesThePredicate_DoesNotConfirmTheIndexedFeature()
    {
        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "SET ANSI_NULLS OFF;");
            await ExecuteAsync(connection, "CREATE PROCEDURE dbo.NullsOff AS SELECT Id FROM dbo.Nulls WHERE W = NULL;");
        }

        var finding = new SetOptionFinding(
            SetOptionFindingKind.AnsiNullsOffBlocksIndexedFeature, "dbo.NullsOff", "dbo.NullsOff", 1, 1, "dbo.Nulls", "IX_Missing");

        AssertRefuted(await VerifyAsync(new SetOptionAnsiNullsOffVerifier(), finding, "EXEC dbo.NullsOff;"));
    }

    [Fact]
    public async Task QuotedIdentifierOff_ARestoredSettingThatOnlyChangesWhatAPredicateReads_DoesNotConfirmTheIndexedFeature()
    {
        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER OFF;");
            await ExecuteAsync(connection, "CREATE PROCEDURE dbo.QuotedOff AS SELECT Id FROM dbo.Wide WHERE \"Name\" = 'n1';");
        }

        var finding = new SetOptionFinding(
            SetOptionFindingKind.QuotedIdentifierOffBlocksIndexedFeature, "dbo.QuotedOff", "dbo.QuotedOff", 1, 1, "dbo.Wide", "IX_Missing");

        AssertRefuted(await VerifyAsync(new SetOptionQuotedIdentifierOffVerifier(), finding, "EXEC dbo.QuotedOff;"));
    }

    [Fact]
    public async Task ScanForced_ARewriteThatIsTheOneForcingTheScan_DoesNotConfirmALostSeek()
    {
        await ExecuteAsync("CREATE INDEX IX_Wide_Name ON dbo.Wide (Name);");
        var finding = new TypedPredicateFinding(
            Verdict.ScanForced,
            new PredicateOperand.Column("dbo.Wide", "Name", new SqlType(SqlTypeCategory.NVarChar, Length: 40), Indexed: true, Depth: 0, Provenance: null!),
            new PredicateOperand.Value(new SqlType(SqlTypeCategory.VarChar, Length: 2), IsLiteral: true, LiteralText: "'n1'"),
            "=", Source, 1, 1);

        AssertRefuted(await VerifyAsync(new ScanForcedVerifier(), finding, "SELECT Id FROM dbo.Wide WHERE Name = 'n1';"));
    }

    [Fact]
    public async Task FilteredIndexParameter_ARecompiledPlanThatNeverUsesTheFilteredIndex_DoesNotConfirmTheClaim()
    {
        await ExecuteAsync("CREATE PROCEDURE dbo.Filtered AS BEGIN DECLARE @v INT = NULL; SELECT Id FROM dbo.Nulls WHERE W = @v; END");
        var finding = new FilteredIndexParameterMismatchFinding(
            "dbo.Nulls", "W", "IX_Missing", "1", "@v", false, "=", "dbo.Filtered", 1, 1);

        AssertRefuted(await VerifyAsync(new FilteredIndexParameterVerifier(), finding, "EXEC dbo.Filtered;"));
    }

    [Fact]
    public async Task CheckConstraintInterval_AWriteThatOnlyLosesItsConstraintCheck_DoesNotConfirmAFoldedPredicate()
    {
        await ExecuteAsync("ALTER TABLE dbo.Lean ADD CONSTRAINT CK_Lean_V CHECK (V > 0);");
        var finding = new CheckConstraintPredicateContradictionFinding(
            CheckConstraintPredicateContradictionKind.CheckConstraintInterval, "dbo.Lean", "V", "CK_Lean_V", Source, 1, 1);

        AssertRefuted(await VerifyAsync(new CheckConstraintIntervalVerifier(), finding, "UPDATE dbo.Lean SET V = V + 1 WHERE Id = 1;"));
    }

    [Fact]
    public async Task UntrustedCheckConstraint_AWriteThatOnlyGainsItsConstraintCheck_DoesNotConfirmALostFold()
    {
        await ExecuteAsync("ALTER TABLE dbo.Nulls ADD CONSTRAINT CK_Nulls_V CHECK (V >= 0);");
        await ExecuteAsync("ALTER TABLE dbo.Nulls NOCHECK CONSTRAINT CK_Nulls_V;");
        var finding = new UntrustedConstraintFinding(
            UntrustedConstraintFindingKind.CheckConstraint, "CK_Nulls_V", "dbo.Nulls", Source, 1);

        AssertRefuted(await VerifyAsync(new UntrustedCheckConstraintVerifier(), finding, "UPDATE dbo.Nulls SET V = V + 1 WHERE Id = 1;"));
    }

    [Fact]
    public async Task ConcatNullOff_ARestoredSettingThatOnlyEmptiesThePredicate_DoesNotConfirmTheIndexedFeature()
    {
        await ExecuteAsync(
            "CREATE PROCEDURE dbo.ConcatOff AS BEGIN SET CONCAT_NULL_YIELDS_NULL OFF; SELECT Id FROM dbo.Wide WHERE Name = 'n1' + CAST(NULL AS VARCHAR(5)); END");
        var finding = new SetOptionFinding(
            SetOptionFindingKind.ConcatNullYieldsNullOffBlocksIndexedFeature, "dbo.ConcatOff", "dbo.ConcatOff", 1, 1, "dbo.Wide", "IX_Missing");

        AssertRefuted(await VerifyAsync(new SetOptionConcatNullYieldsNullOffVerifier(), finding, "EXEC dbo.ConcatOff;"));
    }
}
