using JoinCase = SilentScan.Tests.Predicates.PartialCompositeForeignKeyWrappedPairEngineAgreementTests.JoinCase;

namespace SilentScan.Tests.Predicates;

public sealed class PartialCompositeForeignKeyChildSourceFixture : ScannedDatabaseFixture
{
    internal const string Ddl = """
        CREATE TABLE dbo.One (k INT NOT NULL PRIMARY KEY);
        GO
        INSERT INTO dbo.One (k) VALUES (1);
        GO
        CREATE TABLE dbo.RefK (a INT NOT NULL, b INT NOT NULL, CONSTRAINT PK_RefK PRIMARY KEY (a, b));
        GO
        CREATE TABLE dbo.ChK (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, cb INT NULL,
            CONSTRAINT FK_ChK_RefK FOREIGN KEY (a, cb) REFERENCES dbo.RefK (a, b));
        GO
        INSERT INTO dbo.RefK (a, b) VALUES (1, 1), (1, 2);
        INSERT INTO dbo.ChK (id, a, cb) VALUES (10, 1, 1), (11, 1, 2);
        GO
        CREATE VIEW dbo.VChK AS SELECT id, a, cb FROM dbo.ChK;
        GO
        CREATE VIEW dbo.VRefK AS SELECT a, b FROM dbo.RefK;
        GO
        CREATE SYNONYM dbo.SynChK FOR dbo.ChK;
        GO
        CREATE SYNONYM dbo.SynRefK FOR dbo.RefK;
        GO
        """;

    protected override string Script => Ddl + "\n" + string.Concat(PartialCompositeForeignKeyChildSourceEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.ModuleStatement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyChildSourceEngineAgreementTests(PartialCompositeForeignKeyChildSourceFixture fixture) : IClassFixture<PartialCompositeForeignKeyChildSourceFixture>
{
    private const string DistinctParents = "DISTINCT p.b";

    private const string Derived = "dbo.ChK c CROSS JOIN (SELECT cb FROM dbo.ChK) x JOIN dbo.RefK p ON c.a = p.a";

    private const string DerivedUnqualified = "dbo.ChK c CROSS JOIN (SELECT cb AS xcb FROM dbo.ChK) x JOIN dbo.RefK p ON c.a = p.a";

    private const string View = "dbo.ChK c CROSS JOIN dbo.VChK x JOIN dbo.RefK p ON c.a = p.a";

    private const string Cte = "dbo.ChK c CROSS JOIN x JOIN dbo.RefK p ON c.a = p.a";

    private const string CteDefinition = "WITH x AS (SELECT cb FROM dbo.ChK) ";

    private const string Apply = "dbo.ChK c CROSS APPLY (SELECT k.cb FROM dbo.ChK k) x JOIN dbo.RefK p ON c.a = p.a";

    private const string CorrelatedApply = "dbo.ChK c CROSS APPLY (SELECT k.cb FROM dbo.ChK k WHERE k.a = c.a) x JOIN dbo.RefK p ON c.a = p.a";

    private const string Synonym = "dbo.ChK c CROSS JOIN dbo.SynChK x JOIN dbo.RefK p ON c.a = p.a";

    private const string Own = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a";

    private const string ReferencedDerived = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a JOIN (SELECT a, b FROM dbo.RefK) d ON d.a = c.a";

    private const string ReferencedView = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a JOIN dbo.VRefK d ON d.a = c.a";

    private const string ReferencedSynonym = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a JOIN dbo.SynRefK d ON d.a = c.a";

    private const string ReferencedSecondAlias = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a JOIN dbo.RefK d ON d.a = c.a";

    private const string DeclareVariable = "DECLARE @v INT = 1; ";

    private static JoinCase Fans(string name, string from, string? where = null, string prefix = "", string? statement = null) =>
        new(name, from, where, "c.id", true, true, "b", DistinctParents, prefix, statement);

    private static JoinCase Pinned(string name, string from, string? where = null, string prefix = "", string? statement = null) =>
        new(name, from, where, "c.id", false, false, null, DistinctParents, prefix, statement);

    private static string Update(string from) => $"UPDATE c SET a = c.a FROM {from};";

    private static string Delete(string from) => $"DELETE c FROM {from};";

    internal static readonly JoinCase[] Cases =
    [
        Pinned("OwnChildColumn", Own + " AND ISNULL(c.cb, -9) = p.b"),
        Pinned("OwnChildColumnBesideAnUnrelatedDerivedTable", Derived + " AND ISNULL(c.cb, -9) = p.b"),
        Pinned("OwnUnqualifiedChildColumnBesideADerivedTable", DerivedUnqualified + " AND ISNULL(cb, -9) = p.b"),
        Pinned("OwnUnqualifiedChildColumn", Own + " AND ISNULL(cb, -9) = p.b"),
        Pinned("OwnChildColumnInWhere", Own, "ISNULL(c.cb, -9) = p.b"),
        Pinned("OwnChildColumnInAnotherInnerJoin", Own + " JOIN dbo.One o ON ISNULL(c.cb, -9) = p.b"),
        Pinned("UpdateOwnChildColumn", Own + " AND ISNULL(c.cb, -9) = p.b", null, string.Empty, Update(Own + " AND ISNULL(c.cb, -9) = p.b")),
        Pinned("DeleteOwnChildColumn", Own + " AND ISNULL(c.cb, -9) = p.b", null, string.Empty, Delete(Own + " AND ISNULL(c.cb, -9) = p.b")),
        Fans("ChildColumnFromDerivedTable", Derived + " AND ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromDerivedTableReversed", Derived + " AND p.b = ISNULL(x.cb, -9)"),
        Fans("ChildColumnFromDerivedTableNested", Derived + " AND CAST(ISNULL(x.cb, -9) AS BIGINT) + 0 = p.b"),
        Fans("ChildColumnFromDerivedTableBare", Derived + " AND x.cb = p.b"),
        Fans("ChildColumnFromDerivedTableUnqualified", DerivedUnqualified + " AND ISNULL(xcb, -9) = p.b"),
        Fans("ChildColumnFromDerivedTableInWhere", Derived, "ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromDerivedTableInAnotherInnerJoin", Derived + " JOIN dbo.One o ON ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromView", View + " AND ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromViewReversed", View + " AND p.b = ISNULL(x.cb, -9)"),
        Fans("ChildColumnFromViewNested", View + " AND CAST(ISNULL(x.cb, -9) AS BIGINT) + 0 = p.b"),
        Fans("ChildColumnFromCte", Cte + " AND ISNULL(x.cb, -9) = p.b", prefix: CteDefinition),
        Fans("ChildColumnFromCteReversed", Cte + " AND p.b = ISNULL(x.cb, -9)", prefix: CteDefinition),
        Fans("ChildColumnFromCteNested", Cte + " AND CAST(ISNULL(x.cb, -9) AS BIGINT) + 0 = p.b", prefix: CteDefinition),
        Fans("ChildColumnFromApply", Apply + " AND ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromApplyReversed", Apply + " AND p.b = ISNULL(x.cb, -9)"),
        Fans("ChildColumnFromApplyNested", Apply + " AND CAST(ISNULL(x.cb, -9) AS BIGINT) + 0 = p.b"),
        Fans("ChildColumnFromCorrelatedApply", CorrelatedApply + " AND ISNULL(x.cb, -9) = p.b"),
        Fans("ChildColumnFromSynonymSecondOccurrence", Synonym + " AND ISNULL(x.cb, -9) = p.b"),
        Fans("UpdateChildColumnFromDerivedTable", Derived + " AND ISNULL(x.cb, -9) = p.b", null, string.Empty, Update(Derived + " AND ISNULL(x.cb, -9) = p.b")),
        Fans("DeleteChildColumnFromDerivedTable", Derived + " AND ISNULL(x.cb, -9) = p.b", null, string.Empty, Delete(Derived + " AND ISNULL(x.cb, -9) = p.b")),
        new("ChildColumnFromOuterScopeStaysConstantPerOuterRow",
            "dbo.ChK o CROSS APPLY (SELECT k.id AS kid, p.b AS pb FROM dbo.ChK k JOIN dbo.RefK p ON k.a = p.a AND ISNULL(o.cb, -9) = p.b) y",
            null, "o.id, y.kid", false, false, null, "DISTINCT y.pb"),
        new("BareColumnFromOuterScopeStaysConstantPerOuterRow",
            "dbo.ChK o CROSS APPLY (SELECT k.id AS kid, p.b AS pb FROM dbo.ChK k JOIN dbo.RefK p ON k.a = p.a AND o.cb = p.b) y",
            null, "o.id, y.kid", false, false, null, "DISTINCT y.pb"),
        new("ShadowedChildAliasInsideApply",
            "dbo.ChK c CROSS APPLY (SELECT c.id AS cid, p.b AS pb FROM dbo.ChK c JOIN dbo.RefK p ON c.a = p.a AND ISNULL(c.cb, -9) = p.b) y",
            null, "y.cid", false, false, null, "DISTINCT y.pb"),
        new("ShadowedChildAliasInsideApplyWithDerivedSource",
            "dbo.ChK c CROSS APPLY (SELECT c.id AS cid, p.b AS pb FROM dbo.ChK c CROSS JOIN (SELECT cb FROM dbo.ChK) x JOIN dbo.RefK p ON c.a = p.a AND ISNULL(x.cb, -9) = p.b) y",
            null, "y.cid", true, true, "b", "DISTINCT y.pb"),
        Fans("ReferencedColumnPinnedByLiteralThroughDerivedTable", ReferencedDerived + " AND d.b = 1"),
        Fans("ReferencedColumnPinnedByLiteralThroughView", ReferencedView + " AND d.b = 1"),
        Fans("ReferencedColumnPinnedByLiteralThroughSynonym", ReferencedSynonym + " AND d.b = 1"),
        Fans("ReferencedColumnPinnedByLiteralThroughSecondAlias", ReferencedSecondAlias + " AND d.b = 1"),
        Fans("ReferencedColumnPinnedByVariableThroughDerivedTable", ReferencedDerived + " AND d.b = @v", null, DeclareVariable),
        Fans("ReferencedColumnEquatedThroughDerivedTable", ReferencedDerived + " AND d.b = c.cb"),
        Fans("ReferencedColumnEquatedThroughView", ReferencedView + " AND d.b = c.cb"),
        Fans("ReferencedColumnEquatedThroughSynonym", ReferencedSynonym + " AND d.b = c.cb"),
        Fans("ReferencedColumnEquatedThroughSecondAlias", ReferencedSecondAlias + " AND d.b = c.cb"),
        Pinned("IsNullOfAChildColumnWithAVariable", Own + " AND ISNULL(c.cb, @v) = p.b", null, DeclareVariable),
        new("ChildArithmeticWithAVariable", Own + " AND c.cb + @v = p.b", null, "c.id", false, false, null, DistinctParents, DeclareVariable),
        new("ChildArithmeticWithAVariableAssignedInTheSameSelect", Own + " AND c.cb + @v = p.b", null, "c.id", false, false, null, DistinctParents, DeclareVariable,
            "SELECT @v = c.cb FROM " + Own + " AND c.cb + @v = p.b;"),
        Pinned("ReferencedColumnPinnedByLiteralOnTheJoinedRow", Own + " AND p.b = 1"),
        Pinned("ReferencedColumnPinnedByVariableOnTheJoinedRow", Own + " AND p.b = @v", null, DeclareVariable),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var joinCase in Cases)
        {
            data.Add(joinCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task ScannerReportsExactlyTheJoinsThatTheEngineFansOutWhereverTheChildAndReferencedColumnsComeFromOnBothServers(string name) =>
        PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(Cases.Single(c => c.Name == name), fixture.Servers);
}
