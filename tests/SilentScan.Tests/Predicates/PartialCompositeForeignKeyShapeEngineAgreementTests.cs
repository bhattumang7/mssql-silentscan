using SilentScan.Core.Predicates;
using JoinCase = SilentScan.Tests.Predicates.PartialCompositeForeignKeyWrappedPairEngineAgreementTests.JoinCase;

namespace SilentScan.Tests.Predicates;

public sealed class PartialCompositeForeignKeyShapeFixture : ScannedDatabaseFixture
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
        CREATE SCHEMA s;
        GO
        CREATE TABLE s.RefK (a INT NOT NULL, b INT NOT NULL, CONSTRAINT PK_sRefK PRIMARY KEY (a, b));
        GO
        CREATE TABLE s.ChK (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, cb INT NULL,
            CONSTRAINT FK_sChK_sRefK FOREIGN KEY (a, cb) REFERENCES s.RefK (a, b));
        GO
        INSERT INTO s.RefK (a, b) VALUES (1, 1), (1, 2);
        INSERT INTO s.ChK (id, a, cb) VALUES (10, 1, 1), (11, 1, 2);
        GO
        CREATE TABLE dbo.Emp (TenantId INT NOT NULL, Id INT NOT NULL, ParentId INT NULL, x INT NOT NULL, CONSTRAINT PK_Emp PRIMARY KEY (TenantId, Id),
            CONSTRAINT FK_Emp_Parent FOREIGN KEY (TenantId, ParentId) REFERENCES dbo.Emp (TenantId, Id));
        GO
        INSERT INTO dbo.Emp (TenantId, Id, ParentId, x) VALUES (1, 1, NULL, 0), (1, 2, 1, 0), (1, 3, 1, 0), (2, 1, NULL, 0), (2, 2, 1, 0), (2, 3, 2, 0), (3, 1, 2, 0), (3, 2, 1, 0);
        GO
        CREATE TABLE dbo.Node2 (a INT NOT NULL, b INT NOT NULL, pa INT NULL, pb INT NULL, CONSTRAINT PK_Node2 PRIMARY KEY (a, b),
            CONSTRAINT FK_Node2 FOREIGN KEY (pa, pb) REFERENCES dbo.Node2 (a, b));
        GO
        INSERT INTO dbo.Node2 (a, b, pa, pb) VALUES (1, 1, 1, 1), (1, 2, 1, 1), (1, 3, 1, 1);
        GO
        CREATE TABLE dbo.Ship (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b INT NOT NULL, a2 INT NOT NULL, b2 INT NOT NULL,
            CONSTRAINT FK_Ship_First FOREIGN KEY (a, b) REFERENCES dbo.RefK (a, b),
            CONSTRAINT FK_Ship_Second FOREIGN KEY (a2, b2) REFERENCES dbo.RefK (a, b));
        GO
        INSERT INTO dbo.Ship (id, a, b, a2, b2) VALUES (1, 1, 1, 1, 2), (2, 1, 2, 1, 1);
        GO
        CREATE TABLE dbo.MidK (k INT NOT NULL);
        INSERT INTO dbo.MidK (k) VALUES (1), (2);
        GO
        CREATE VIEW dbo.VMidK AS SELECT k FROM dbo.MidK;
        GO
        CREATE TABLE dbo.RefB (a INT NOT NULL, b BIGINT NOT NULL, CONSTRAINT PK_RefB PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChB (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b BIGINT NOT NULL,
            CONSTRAINT FK_ChB_RefB FOREIGN KEY (a, b) REFERENCES dbo.RefB (a, b));
        CREATE TABLE dbo.MidFloat (k FLOAT NOT NULL);
        CREATE TABLE dbo.MidBig (k BIGINT NOT NULL);
        GO
        INSERT INTO dbo.RefB (a, b) VALUES (1, 9007199254740992), (1, 9007199254740993);
        INSERT INTO dbo.ChB (id, a, b) VALUES (1, 1, 9007199254740992);
        INSERT INTO dbo.MidFloat (k) VALUES (9007199254740992);
        INSERT INTO dbo.MidBig (k) VALUES (9007199254740992);
        GO
        CREATE TABLE dbo.RefI (a INT NOT NULL, b INT NOT NULL, CONSTRAINT PK_RefI PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChI (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b INT NOT NULL,
            CONSTRAINT FK_ChI_RefI FOREIGN KEY (a, b) REFERENCES dbo.RefI (a, b));
        CREATE TABLE dbo.MidReal (k REAL NOT NULL);
        CREATE TABLE dbo.MidText (k VARCHAR(20) NOT NULL);
        GO
        INSERT INTO dbo.RefI (a, b) VALUES (1, 16777216), (1, 16777217);
        INSERT INTO dbo.ChI (id, a, b) VALUES (1, 1, 16777216);
        INSERT INTO dbo.MidReal (k) VALUES (16777216);
        INSERT INTO dbo.MidText (k) VALUES ('16777216'), ('016777216');
        GO
        CREATE TABLE dbo.RefD38 (a INT NOT NULL, b DECIMAL(38, 0) NOT NULL, CONSTRAINT PK_RefD38 PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChD38 (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b DECIMAL(38, 0) NOT NULL,
            CONSTRAINT FK_ChD38 FOREIGN KEY (a, b) REFERENCES dbo.RefD38 (a, b));
        CREATE TABLE dbo.RefD15 (a INT NOT NULL, b DECIMAL(15, 0) NOT NULL, CONSTRAINT PK_RefD15 PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChD15 (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b DECIMAL(15, 0) NOT NULL,
            CONSTRAINT FK_ChD15 FOREIGN KEY (a, b) REFERENCES dbo.RefD15 (a, b));
        CREATE TABLE dbo.RefD8 (a INT NOT NULL, b DECIMAL(8, 0) NOT NULL, CONSTRAINT PK_RefD8 PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChD8 (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b DECIMAL(8, 0) NOT NULL,
            CONSTRAINT FK_ChD8 FOREIGN KEY (a, b) REFERENCES dbo.RefD8 (a, b));
        CREATE TABLE dbo.RefM (a INT NOT NULL, b MONEY NOT NULL, CONSTRAINT PK_RefM PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChM (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b MONEY NOT NULL,
            CONSTRAINT FK_ChM FOREIGN KEY (a, b) REFERENCES dbo.RefM (a, b));
        GO
        INSERT INTO dbo.RefD38 (a, b) VALUES (1, 9007199254740992), (1, 9007199254740993);
        INSERT INTO dbo.ChD38 (id, a, b) VALUES (1, 1, 9007199254740992);
        INSERT INTO dbo.RefD15 (a, b) VALUES (1, 999999999999998), (1, 999999999999999);
        INSERT INTO dbo.ChD15 (id, a, b) VALUES (1, 1, 999999999999998);
        INSERT INTO dbo.RefD8 (a, b) VALUES (1, 16777216), (1, 16777217);
        INSERT INTO dbo.ChD8 (id, a, b) VALUES (1, 1, 16777216);
        INSERT INTO dbo.RefM (a, b) VALUES (1, 922337203685477.5807), (1, 922337203685477.5806);
        INSERT INTO dbo.ChM (id, a, b) VALUES (1, 1, 922337203685477.5807);
        GO
        CREATE TABLE dbo.RefQ (a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, CONSTRAINT PK_RefQ PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChQ (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            CONSTRAINT FK_ChQ FOREIGN KEY (a, b) REFERENCES dbo.RefQ (a, b));
        CREATE TABLE dbo.MidQ (k NVARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);
        CREATE TABLE dbo.RefW (a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL, CONSTRAINT PK_RefW PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChW (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL,
            CONSTRAINT FK_ChW FOREIGN KEY (a, b) REFERENCES dbo.RefW (a, b));
        CREATE TABLE dbo.MidW (k NVARCHAR(10) COLLATE Latin1_General_100_CI_AS NOT NULL);
        GO
        INSERT INTO dbo.RefQ (a, b) VALUES (1, 'ss'), (1, CHAR(223));
        INSERT INTO dbo.ChQ (id, a, b) VALUES (1, 1, 'ss');
        INSERT INTO dbo.MidQ (k) VALUES (N'ss');
        INSERT INTO dbo.RefW (a, b) VALUES (1, 'ss'), (1, 'a');
        INSERT INTO dbo.ChW (id, a, b) VALUES (1, 1, 'ss');
        INSERT INTO dbo.MidW (k) VALUES (N'ss'), (N'a');
        GO
        CREATE TABLE dbo.RefN (a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL, CONSTRAINT PK_RefN PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChN (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL,
            CONSTRAINT FK_ChN FOREIGN KEY (a, b) REFERENCES dbo.RefN (a, b));
        CREATE TABLE dbo.MidInt (k INT NOT NULL);
        CREATE TABLE dbo.RefT (a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL, CONSTRAINT PK_RefT PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChT (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL,
            CONSTRAINT FK_ChT FOREIGN KEY (a, b) REFERENCES dbo.RefT (a, b));
        CREATE TABLE dbo.MidDateTime (k DATETIME NOT NULL);
        CREATE TABLE dbo.RefG (a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL, CONSTRAINT PK_RefG PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChG (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b VARCHAR(40) COLLATE Latin1_General_CS_AS NOT NULL,
            CONSTRAINT FK_ChG FOREIGN KEY (a, b) REFERENCES dbo.RefG (a, b));
        CREATE TABLE dbo.MidGuid (k UNIQUEIDENTIFIER NOT NULL);
        GO
        INSERT INTO dbo.RefN (a, b) VALUES (1, '1'), (1, '01');
        INSERT INTO dbo.ChN (id, a, b) VALUES (1, 1, '1');
        INSERT INTO dbo.MidInt (k) VALUES (1);
        INSERT INTO dbo.RefT (a, b) VALUES (1, '2020-01-01'), (1, '20200101');
        INSERT INTO dbo.ChT (id, a, b) VALUES (1, 1, '2020-01-01');
        INSERT INTO dbo.MidDateTime (k) VALUES ('2020-01-01');
        INSERT INTO dbo.RefG (a, b) VALUES (1, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'), (1, 'AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA');
        INSERT INTO dbo.ChG (id, a, b) VALUES (1, 1, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa');
        INSERT INTO dbo.MidGuid (k) VALUES ('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa');
        GO
        CREATE TABLE dbo.MidBit (k BIT NOT NULL);
        CREATE TABLE dbo.MidMoney (k MONEY NOT NULL);
        CREATE TABLE dbo.RefSm (a INT NOT NULL, b SMALLMONEY NOT NULL, CONSTRAINT PK_RefSm PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChSm (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b SMALLMONEY NOT NULL,
            CONSTRAINT FK_ChSm FOREIGN KEY (a, b) REFERENCES dbo.RefSm (a, b));
        GO
        INSERT INTO dbo.MidBit (k) VALUES (1);
        INSERT INTO dbo.MidMoney (k) VALUES (1);
        INSERT INTO dbo.RefSm (a, b) VALUES (1, 200000.0001), (1, 200000.0002);
        INSERT INTO dbo.ChSm (id, a, b) VALUES (1, 1, 200000.0001);
        GO
        CREATE TABLE dbo.RefDt (a INT NOT NULL, b DATETIME NOT NULL, CONSTRAINT PK_RefDt PRIMARY KEY (a, b));
        CREATE TABLE dbo.ChDt (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b DATETIME NOT NULL,
            CONSTRAINT FK_ChDt FOREIGN KEY (a, b) REFERENCES dbo.RefDt (a, b));
        CREATE TABLE dbo.MidDateTime2 (k DATETIME2(0) NOT NULL);
        CREATE TABLE dbo.MidDate (k DATE NOT NULL);
        GO
        INSERT INTO dbo.RefDt (a, b) VALUES (1, '2020-01-01T00:00:00'), (1, '2020-01-01T00:00:00.003');
        INSERT INTO dbo.ChDt (id, a, b) VALUES (1, 1, '2020-01-01T00:00:00');
        INSERT INTO dbo.MidDateTime2 (k) VALUES ('2020-01-01T00:00:00');
        INSERT INTO dbo.MidDate (k) VALUES ('2020-01-01');
        GO
        """;

    protected override string Script => Ddl + "\n" + string.Concat(PartialCompositeForeignKeyShapeEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Join.Procedure} AS BEGIN {c.Join.ModuleStatement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyShapeEngineAgreementTests(PartialCompositeForeignKeyShapeFixture fixture) : IClassFixture<PartialCompositeForeignKeyShapeFixture>
{
    internal sealed record ShapeCase(JoinCase Join, int Findings);

    private const string EmpKey = "c.TenantId, c.Id";

    private const string EmpReferenced = "DISTINCT CONCAT(p.TenantId, ':', p.Id)";

    private const string EmpTables = "dbo.Emp c JOIN dbo.Emp p ON ";

    private const string EmpTablesReferencedFirst = "dbo.Emp p JOIN dbo.Emp c ON ";

    private const string EmpComma = "dbo.Emp c, dbo.Emp p";

    private const string EmpCommaReferencedFirst = "dbo.Emp p, dbo.Emp c";

    private const string EmpFull = "c.TenantId = p.TenantId AND c.ParentId = p.Id";

    private const string ShipReferenced = "DISTINCT CONCAT(p.a, ':', p.b)";

    private const string ShipJoin = "dbo.Ship s JOIN dbo.RefK p ON ";

    private const string Referenced = "DISTINCT p.b";

    private const string Own = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a";

    private const string OwnFull = "dbo.ChK c JOIN dbo.RefK p ON c.a = p.a AND c.cb = p.b";

    private const string Temp = "CREATE TABLE #m (k INT NOT NULL); INSERT INTO #m (k) VALUES (1), (2); ";

    private const string TableVariable = "DECLARE @m TABLE (k INT NOT NULL); INSERT INTO @m (k) VALUES (1), (2); ";

    private const string CteSource = "WITH m AS (SELECT k FROM dbo.MidK) ";

    private const string Chain = "c.cb = x.k AND x.k = p.b";

    private static ShapeCase Silent(string name, string from, string? where = null, string key = "c.id", string counted = Referenced, string prefix = "", string? statement = null) =>
        new(new JoinCase(name, from, where, key, false, false, null, counted, prefix, statement), 0);

    private static ShapeCase Reported(string name, string from, string? where = null, string key = "c.id", string counted = Referenced, string prefix = "", string? statement = null, string? missing = "b", int findings = 1) =>
        new(new JoinCase(name, from, where, key, true, true, missing, counted, prefix, statement), findings);

    private static ShapeCase KnownMiss(string name, string from, string? where = null, string key = "c.id", string counted = Referenced, string prefix = "") =>
        new(new JoinCase(name, from, where, key, true, false, null, counted, prefix), 0);

    private static ShapeCase KnownFalsePositive(string name, string from, string? where = null, string key = "c.id", string counted = Referenced, string prefix = "") =>
        new(new JoinCase(name, from, where, key, false, true, null, counted, prefix), 1);

    private static ShapeCase EmpSilent(string name, string from, string? where = null, string? statement = null) =>
        Silent(name, from, where, EmpKey, EmpReferenced, string.Empty, statement);

    private static ShapeCase EmpReported(string name, string from, string missing, string? where = null, string? statement = null) =>
        Reported(name, from, where, EmpKey, EmpReferenced, string.Empty, statement, missing);

    private static string Update(string from, string? where = null) => $"UPDATE c SET x = p.Id FROM {from}{(where is null ? string.Empty : " WHERE " + where)};";

    private static string Delete(string from, string? where = null) => $"DELETE c FROM {from}{(where is null ? string.Empty : " WHERE " + where)};";

    private static IEnumerable<ShapeCase> SelfReferencing() =>
    [
        EmpSilent("SelfFull", EmpTables + EmpFull),
        EmpSilent("SelfFullSwappedOperands", EmpTables + "p.TenantId = c.TenantId AND p.Id = c.ParentId"),
        EmpSilent("SelfFullReferencedFirst", EmpTablesReferencedFirst + EmpFull),
        EmpSilent("SelfFullReferencedFirstSwappedOperands", EmpTablesReferencedFirst + "p.Id = c.ParentId AND p.TenantId = c.TenantId"),
        EmpSilent("SelfFullLeft", "dbo.Emp c LEFT JOIN dbo.Emp p ON " + EmpFull),
        EmpSilent("SelfFullSplitBetweenOnAndWhere", EmpTables + "c.TenantId = p.TenantId", "c.ParentId = p.Id"),
        EmpSilent("SelfFullComma", EmpComma, EmpFull),
        EmpSilent("SelfFullCommaReferencedFirst", EmpCommaReferencedFirst, EmpFull),
        EmpSilent("SelfFullUpdate", EmpTables + EmpFull, null, Update(EmpTables + EmpFull)),
        EmpSilent("SelfFullUpdateReferencedFirst", EmpTablesReferencedFirst + EmpFull, null, Update(EmpTablesReferencedFirst + EmpFull)),
        EmpSilent("SelfFullDelete", EmpTables + EmpFull, null, Delete(EmpTables + EmpFull)),
        EmpSilent("SelfFullDeleteReferencedFirst", EmpTablesReferencedFirst + EmpFull, null, Delete(EmpTablesReferencedFirst + EmpFull)),
        EmpSilent("SelfFullCommaUpdate", EmpComma, EmpFull, Update(EmpComma, EmpFull)),
        EmpSilent("SelfFullCommaDelete", EmpCommaReferencedFirst, EmpFull, Delete(EmpCommaReferencedFirst, EmpFull)),
        EmpSilent("SelfFullBothDirections", EmpTables + EmpFull + " AND p.ParentId = c.Id"),
        Silent("SelfFullThreeAliases", EmpTables + EmpFull + " JOIN dbo.Emp g ON p.TenantId = g.TenantId AND p.ParentId = g.Id", null, EmpKey, "DISTINCT CONCAT(g.TenantId, ':', g.Id)"),
        EmpReported("SelfPartialSharedColumnOnly", EmpTables + "c.TenantId = p.TenantId", "Id"),
        EmpReported("SelfPartialSharedColumnOnlyReferencedFirst", EmpTablesReferencedFirst + "c.TenantId = p.TenantId", "Id"),
        EmpReported("SelfPartialParentOnly", EmpTables + "c.ParentId = p.Id", "TenantId"),
        EmpReported("SelfPartialParentOnlyReferencedFirst", EmpTablesReferencedFirst + "c.ParentId = p.Id", "TenantId"),
        Reported("SelfPartialParentOnlySwappedRoles", EmpTables + "p.ParentId = c.Id", null, "p.TenantId, p.Id", "DISTINCT CONCAT(c.TenantId, ':', c.Id)", missing: "TenantId"),
        EmpReported("SelfPartialUpdate", EmpTables + "c.ParentId = p.Id", "TenantId", null, Update(EmpTables + "c.ParentId = p.Id")),
        EmpReported("SelfPartialDelete", EmpTablesReferencedFirst + "c.ParentId = p.Id", "TenantId", null, Delete(EmpTablesReferencedFirst + "c.ParentId = p.Id")),
        Reported("SelfPartialInBothDirections", "dbo.Node2 c JOIN dbo.Node2 p ON c.pa = p.a AND p.pb = c.b", null, "c.a, c.b", "DISTINCT CONCAT(p.a, ':', p.b)", missing: null),
        EmpReported("SelfPartialComma", EmpComma, "TenantId", "c.ParentId = p.Id"),
        EmpReported("SelfPartialCommaSharedColumnOnly", EmpComma, "Id", "c.TenantId = p.TenantId"),
        EmpSilent("SelfFullCommaThreeAliases", "dbo.Emp c, dbo.Emp p, dbo.Emp g", EmpFull + " AND p.TenantId = g.TenantId AND p.ParentId = g.Id"),
        EmpSilent("SelfJoinOfARowToItself", EmpTables + "c.TenantId = p.TenantId AND c.Id = p.Id"),
        EmpSilent("SelfJoinOfARowToItselfComma", EmpComma, "c.TenantId = p.TenantId AND c.Id = p.Id"),
        KnownMiss("KnownMissSelfPartialWithALiteralOnTheKeyColumn", EmpTables + "c.TenantId = p.TenantId AND c.Id = 1", null, EmpKey, EmpReferenced),
        EmpSilent("SelfKeyColumnPinnedByAColumnOfTheOtherRow", EmpTables + "c.TenantId = p.TenantId AND p.Id = c.x + 1"),
    ];

    private static IEnumerable<ShapeCase> Shapes() =>
    [
        Silent("TwoKeysFirstFull", ShipJoin + "s.a = p.a AND s.b = p.b", null, "s.id", ShipReferenced),
        Silent("TwoKeysSecondFull", ShipJoin + "s.a2 = p.a AND s.b2 = p.b", null, "s.id", ShipReferenced),
        Reported("TwoKeysFirstPartial", ShipJoin + "s.a = p.a", null, "s.id", ShipReferenced),
        Silent("TwoKeysOneColumnFromEach", ShipJoin + "s.a = p.a AND s.b2 = p.b", null, "s.id", ShipReferenced),
        Reported("TwoKeysBothPartial", ShipJoin + "s.a = p.a AND s.a2 = p.a", null, "s.id", ShipReferenced, findings: 2),
        Silent("TwoKeysTwoReferencedAliases", ShipJoin + "s.a = p.a AND s.b = p.b JOIN dbo.RefK q ON s.a2 = q.a AND s.b2 = q.b", null, "s.id", ShipReferenced),
        Reported("SiblingJoinedOnPartOfTheKeyAfterTheReferencedTable", OwnFull + " JOIN dbo.ChK c2 ON c2.a = p.a", null, "c2.id"),
        Silent("SiblingJoinedFullyAfterTheReferencedTable", OwnFull + " JOIN dbo.ChK c2 ON c2.a = p.a AND c2.cb = p.b", null, "c2.id"),
        Reported("SiblingJoinedOnPartOfTheKeyToANestedJoin", "dbo.ChK c2 JOIN (dbo.RefK p JOIN dbo.ChK c ON c.a = p.a AND c.cb = p.b) ON c2.a = p.a", null, "c2.id"),
        Silent("SiblingJoinedFullyToANestedJoin", "dbo.ChK c2 JOIN (dbo.RefK p JOIN dbo.ChK c ON c.a = p.a AND c.cb = p.b) ON c2.a = p.a AND c2.cb = p.b", null, "c2.id"),
        Silent("SiblingTiedThroughTheFirstChild", OwnFull + " JOIN dbo.ChK c2 ON c2.a = p.a AND c2.cb = c.cb", null, "c2.id"),
        Reported("CommaSiblingJoinedOnPartOfTheKey", "dbo.ChK c, dbo.RefK p, dbo.ChK c2", "c.a = p.a AND c.cb = p.b AND c2.a = p.a", "c2.id"),
        Reported("CommaRepeatedChildBothPartial", "dbo.ChK c, dbo.RefK p, dbo.ChK c2", "c.a = p.a AND c2.a = p.a"),
        Silent("CommaRepeatedChildBothFull", "dbo.ChK c, dbo.RefK p, dbo.ChK c2", "c.a = p.a AND c.cb = p.b AND c2.a = p.a AND c2.cb = p.b"),
        Silent("CommaRepeatedChildTiedToEachOther", "dbo.ChK c, dbo.RefK p, dbo.ChK c2", "c.a = p.a AND c.cb = p.b AND c2.a = p.a AND c2.cb = c.cb", "c2.id"),
        Reported("CommaRepeatedReferencedOnePartial", "dbo.ChK c, dbo.RefK p, dbo.RefK q", "c.a = p.a AND c.cb = p.b AND c.a = q.a", "c.id", "DISTINCT q.b"),
        Silent("CommaRepeatedReferencedBothFull", "dbo.ChK c, dbo.RefK p, dbo.RefK q", "c.a = p.a AND c.cb = p.b AND c.a = q.a AND c.cb = q.b"),
        Silent("ParenthesisedJoinOperandFull", "dbo.ChK c JOIN (dbo.RefK p JOIN dbo.One o ON o.k = p.a) ON c.a = p.a AND c.cb = p.b"),
        Reported("ParenthesisedJoinOperandPartial", "dbo.ChK c JOIN (dbo.RefK p JOIN dbo.One o ON o.k = p.a) ON c.a = p.a"),
        Silent("NestedJoinWithoutParenthesesFull", "dbo.ChK c JOIN dbo.RefK p JOIN dbo.One o ON o.k = p.a ON c.a = p.a AND c.cb = p.b"),
        Reported("NestedJoinWithoutParenthesesPartial", "dbo.ChK c JOIN dbo.RefK p JOIN dbo.One o ON o.k = p.a ON c.a = p.a"),
        Silent("ParenthesisedFirstJoinFull", "(dbo.ChK c JOIN dbo.RefK p ON c.a = p.a AND c.cb = p.b) JOIN dbo.One o ON o.k = c.a"),
        Reported("ParenthesisedFirstJoinPartial", "(dbo.ChK c JOIN dbo.RefK p ON c.a = p.a) JOIN dbo.One o ON o.k = c.a"),
        Silent("RightFull", "dbo.RefK p RIGHT JOIN dbo.ChK c ON c.a = p.a AND c.cb = p.b"),
        Reported("RightPartial", "dbo.RefK p RIGHT JOIN dbo.ChK c ON c.a = p.a"),
        Silent("FullOuterFull", "dbo.ChK c FULL JOIN dbo.RefK p ON c.a = p.a AND c.cb = p.b"),
        Reported("FullOuterPartial", "dbo.ChK c FULL JOIN dbo.RefK p ON c.a = p.a"),
        Silent("ThroughAThirdTableFull", "dbo.ChK c JOIN dbo.One o ON o.k = c.a JOIN dbo.RefK p ON p.a = o.k AND p.b = c.cb"),
        Reported("ThroughAThirdTablePartial", "dbo.ChK c JOIN dbo.One o ON o.k = c.a JOIN dbo.RefK p ON p.a = c.a AND p.a = o.k"),
        Silent("OtherSchemaFull", "s.ChK c JOIN s.RefK p ON c.a = p.a AND c.cb = p.b"),
        Reported("OtherSchemaPartial", "s.ChK c JOIN s.RefK p ON c.a = p.a"),
        Silent("BothSchemasBesideEachOtherFull", OwnFull + " JOIN s.ChK d ON d.id = c.id JOIN s.RefK q ON d.a = q.a AND d.cb = q.b"),
        Reported("BothSchemasBesideEachOtherPartial", OwnFull + " JOIN s.ChK d ON d.id = c.id JOIN s.RefK q ON d.a = q.a", null, "c.id", "DISTINCT q.b"),
        Silent("FullNamesWithoutAliasFull", "dbo.ChK JOIN dbo.RefK ON dbo.ChK.a = dbo.RefK.a AND dbo.ChK.cb = dbo.RefK.b", null, "dbo.ChK.id", "DISTINCT dbo.RefK.b"),
        Reported("FullNamesWithoutAliasPartial", "dbo.ChK JOIN dbo.RefK ON dbo.ChK.a = dbo.RefK.a", null, "dbo.ChK.id", "DISTINCT dbo.RefK.b"),
        Reported("FullNamesWithoutAliasCommaPartial", "dbo.ChK, dbo.RefK", "dbo.ChK.a = dbo.RefK.a", "dbo.ChK.id", "DISTINCT dbo.RefK.b"),
        Silent("DifferentlyCasedAliasesFull", "dbo.ChK c JOIN dbo.RefK P ON C.A = p.a AND c.CB = P.B"),
        Reported("DifferentlyCasedAliasesPartial", "dbo.ChK c JOIN dbo.RefK P ON C.A = p.a"),
        Silent("QuotedAliasesFull", "dbo.ChK [c] JOIN dbo.RefK \"p\" ON \"C\".[a] = [p].a AND [c].\"cb\" = p.[B]"),
        Reported("QuotedAliasesPartial", "dbo.ChK [c] JOIN dbo.RefK \"p\" ON \"C\".[a] = [p].a"),
    ];

    private static IEnumerable<ShapeCase> MiddleSources()
    {
        var sources = new (string Name, string Source, string Prefix)[]
        {
            ("Table", "dbo.MidK x", string.Empty),
            ("Temp", "#m x", Temp),
            ("TableVariable", "@m x", TableVariable),
            ("Derived", "(SELECT k FROM dbo.MidK) x", string.Empty),
            ("DerivedExpression", "(SELECT k + 0 AS k FROM dbo.MidK) x", string.Empty),
            ("Values", "(VALUES (1), (2)) x (k)", string.Empty),
            ("Cte", "m x", CteSource),
            ("View", "dbo.VMidK x", string.Empty),
            ("SecondChildAlias", "(SELECT cb AS k FROM dbo.ChK) x", string.Empty),
        };

        foreach (var (name, source, prefix) in sources)
        {
            var from = $"dbo.ChK c CROSS JOIN {source} JOIN dbo.RefK p ON c.a = p.a";
            yield return Silent($"Through{name}", from, Chain, prefix: prefix);
            yield return Reported($"Through{name}ReferencedLinkOnly", from, "x.k = p.b", prefix: prefix);
            yield return Reported($"Through{name}ChildLinkOnly", from, "c.cb = x.k", prefix: prefix);
            yield return Silent($"Through{name}InOn", $"dbo.ChK c JOIN {source} ON x.k = c.cb JOIN dbo.RefK p ON c.a = p.a AND p.b = x.k", prefix: prefix);
            yield return Silent($"Through{name}Comma", $"dbo.ChK c, {source}, dbo.RefK p", "c.a = p.a AND " + Chain, prefix: prefix);
        }

        yield return Silent("ThroughApply", "dbo.ChK c CROSS APPLY (SELECT k FROM dbo.MidK) x JOIN dbo.RefK p ON c.a = p.a", Chain);
        yield return Reported("ThroughApplyReferencedLinkOnly", "dbo.ChK c CROSS APPLY (SELECT k FROM dbo.MidK) x JOIN dbo.RefK p ON c.a = p.a", "x.k = p.b");
        yield return Silent("ThroughUnqualifiedTempColumn", "dbo.ChK c CROSS JOIN #u x JOIN dbo.RefK p ON c.a = p.a", "c.cb = mk AND mk = p.b",
            prefix: "CREATE TABLE #u (mk INT NOT NULL); INSERT INTO #u (mk) VALUES (1), (2); ");
        yield return Silent("ThroughChildTableUnderAnotherAlias", "dbo.ChK c CROSS JOIN dbo.ChK x JOIN dbo.RefK p ON c.a = p.a", "c.cb = x.cb AND x.cb = p.b");
        yield return Silent("ThroughChildTableJoinedDirectlyToTheReferencedTable", "dbo.ChK x JOIN dbo.RefK p ON x.cb = p.b JOIN dbo.ChK c ON c.cb = x.cb AND c.a = p.a");
        yield return Silent("ThroughReferencedTableUnderAnotherAlias", "dbo.ChK c CROSS JOIN dbo.RefK x JOIN dbo.RefK p ON c.a = p.a", "c.cb = x.b AND x.b = p.b AND c.a = x.a AND c.cb = x.b");
        yield return Silent("ThroughTwoSources", "dbo.ChK c CROSS JOIN #m x CROSS JOIN dbo.MidK y JOIN dbo.RefK p ON c.a = p.a", "c.cb = x.k AND x.k = y.k AND y.k = p.b", prefix: Temp);
        yield return Silent("ThroughOuterQueryAlias",
            "dbo.ChK o CROSS APPLY (SELECT k.id AS kid, p.b AS pb FROM dbo.ChK k JOIN dbo.RefK p ON k.a = p.a AND k.cb = o.cb AND o.cb = p.b) y",
            null, "o.id, y.kid", "DISTINCT y.pb");
        yield return Silent("ThroughAVariable", Own + " AND c.cb = @v AND p.b = @v", prefix: "DECLARE @v INT = 1; ");
        yield return Silent("ThroughTempUpdate", "dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", Chain, prefix: Temp,
            statement: "UPDATE c SET a = c.a FROM dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a WHERE " + Chain + ";");
        yield return Silent("ThroughTempDelete", "dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", Chain, prefix: Temp,
            statement: "DELETE c FROM dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a WHERE " + Chain + ";");
        yield return Silent("LiteralThroughTemp", "dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", "x.k = p.b AND x.k = 1", prefix: Temp);
        yield return Silent("LiteralThroughReferencedTableUnderAnotherAlias", Own + " JOIN dbo.RefK r ON r.a = p.a AND r.b = p.b AND r.b = 1");
        yield return Silent("VariableThroughTemp", "dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", "x.k = p.b AND x.k = @v", prefix: Temp + "DECLARE @v INT = 1; ");
        yield return Silent("ChildExpressionThroughTemp", "dbo.ChK c CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", "ISNULL(c.cb, -9) = x.k AND x.k = p.b", prefix: Temp);
        yield return Reported("OtherChildExpressionThroughTemp", "dbo.ChK c CROSS JOIN dbo.ChK d CROSS JOIN #m x JOIN dbo.RefK p ON c.a = p.a", "ISNULL(d.cb, -9) = x.k AND x.k = p.b", prefix: Temp);
    }

    private static IEnumerable<ShapeCase> OuterJoins()
    {
        foreach (var (name, source, prefix) in new[] { ("Temp", "#m x", Temp), ("Table", "dbo.MidK x", string.Empty) })
        {
            yield return Reported($"{name}OuterOnThatDoesNotFilter", Own + $" LEFT JOIN {source} ON x.k = c.cb AND x.k = p.b", prefix: prefix);
            yield return Silent($"{name}OuterOnMadeFilteringByWhere", Own + $" LEFT JOIN {source} ON x.k = c.cb", "x.k = p.b", prefix: prefix);
            yield return Silent($"{name}OuterOnMadeFilteringByAnotherPredicate", Own + $" LEFT JOIN {source} ON x.k = c.cb AND x.k = p.b", "x.k > 0", prefix: prefix);
            yield return Silent($"{name}OuterOnMadeFilteringByALaterInnerJoin", Own + $" LEFT JOIN {source} ON x.k = c.cb AND x.k = p.b JOIN dbo.MidK y ON y.k = x.k", prefix: prefix);
            yield return Silent($"{name}TwoOuterJoins", $"dbo.ChK c LEFT JOIN {source} ON x.k = c.cb LEFT JOIN dbo.RefK p ON c.a = p.a AND p.b = x.k", prefix: prefix);
            yield return Silent($"{name}InnerThenOuter", $"dbo.ChK c JOIN {source} ON x.k = c.cb LEFT JOIN dbo.RefK p ON c.a = p.a AND p.b = x.k", prefix: prefix);
            yield return Silent($"{name}RightJoinedMiddle", $"{source} RIGHT JOIN dbo.ChK c ON x.k = c.cb JOIN dbo.RefK p ON c.a = p.a AND p.b = x.k", prefix: prefix);
            yield return Silent($"{name}FullJoinedMiddle", $"dbo.ChK c FULL JOIN {source} ON x.k = c.cb JOIN dbo.RefK p ON c.a = p.a AND p.b = x.k", prefix: prefix);
            yield return Reported($"{name}NullRowsKeptByADisjunction", $"dbo.ChK c LEFT JOIN {source} ON x.k = c.cb + 100 JOIN dbo.RefK p ON c.a = p.a", "x.k = p.b OR x.k IS NULL", prefix: prefix);
            var neverMatched = Own + " LEFT JOIN (VALUES (100)) y (k) ON y.k = c.cb AND y.k = p.b";
            yield return Reported($"{name}OuterOnKeptNullRowsByANullTest", neverMatched, "y.k IS NULL", prefix: prefix);
            yield return Reported($"{name}OuterOnKeptNullRowsByAnUnrelatedAlternative", neverMatched, "y.k = 100 OR c.id > 0", prefix: prefix);
            yield return Silent($"{name}OuterOnMadeFilteringByANotNullTest", Own + $" LEFT JOIN {source} ON x.k = c.cb AND x.k = p.b", "x.k IS NOT NULL", prefix: prefix);
            yield return Silent($"{name}OuterOnMadeFilteringByEveryAlternative", Own + $" LEFT JOIN {source} ON x.k = c.cb AND x.k = p.b", "x.k = 1 OR x.k = 2", prefix: prefix);
        }
    }

    private static IEnumerable<ShapeCase> MiddleTypes()
    {
        static string From(string child, string referenced, string middle) =>
            $"dbo.{child} c CROSS JOIN {middle} x JOIN dbo.{referenced} p ON c.a = p.a";

        yield return Reported("BigintKeyThroughFloat", From("ChB", "RefB", "dbo.MidFloat"), Chain.Replace("cb", "b"));
        yield return Reported("BigintKeyThroughDerivedFloat", From("ChB", "RefB", "(SELECT CAST(k AS FLOAT) AS k FROM dbo.MidBig)"), Chain.Replace("cb", "b"));
        yield return Silent("BigintKeyThroughBigint", From("ChB", "RefB", "dbo.MidBig"), Chain.Replace("cb", "b"));
        yield return Reported("BigintKeyThroughFloatLiteral", From("ChB", "RefB", "dbo.MidFloat"), "x.k = p.b AND x.k = 9007199254740992e0");
        yield return Reported("IntKeyThroughReal", From("ChI", "RefI", "dbo.MidReal"), Chain.Replace("cb", "b"));
        yield return Silent("IntKeyThroughFloat", From("ChI", "RefI", "(SELECT CAST(b AS FLOAT) AS k FROM dbo.ChI)"), Chain.Replace("cb", "b"));
        yield return Silent("IntKeyThroughText", From("ChI", "RefI", "dbo.MidText"), Chain.Replace("cb", "b"));
        yield return Reported("WideDecimalKeyThroughFloat", From("ChD38", "RefD38", "dbo.MidFloat"), Chain.Replace("cb", "b"));
        yield return Silent("NarrowDecimalKeyThroughFloat", From("ChD15", "RefD15", "(SELECT CAST(b AS FLOAT) AS k FROM dbo.ChD15)"), Chain.Replace("cb", "b"));
        yield return Reported("EightDigitDecimalKeyThroughReal", From("ChD8", "RefD8", "dbo.MidReal"), Chain.Replace("cb", "b"));
        yield return Reported("MoneyKeyThroughFloat", From("ChM", "RefM", "(SELECT CAST(b AS FLOAT) AS k FROM dbo.ChM)"), Chain.Replace("cb", "b"));
        yield return Reported("SqlCollationKeyThroughUnicode", From("ChQ", "RefQ", "dbo.MidQ"), Chain.Replace("cb", "b"));
        yield return Silent("WindowsCollationKeyThroughUnicode", From("ChW", "RefW", "dbo.MidW"), Chain.Replace("cb", "b"));
        yield return Reported("TextKeyThroughInteger", From("ChN", "RefN", "dbo.MidInt"), Chain.Replace("cb", "b"));
        yield return Reported("TextKeyThroughDatetime", From("ChT", "RefT", "dbo.MidDateTime"), Chain.Replace("cb", "b"));
        yield return Reported("TextKeyThroughUniqueidentifier", From("ChG", "RefG", "dbo.MidGuid"), Chain.Replace("cb", "b"));
        yield return Reported("TextKeyThroughBit", From("ChN", "RefN", "dbo.MidBit"), Chain.Replace("cb", "b"));
        yield return Reported("TextKeyThroughMoney", From("ChN", "RefN", "dbo.MidMoney"), Chain.Replace("cb", "b"));
        yield return Reported("SmallMoneyKeyThroughReal", From("ChSm", "RefSm", "(SELECT CAST(b AS REAL) AS k FROM dbo.ChSm)"), Chain.Replace("cb", "b"));
        yield return Silent("DatetimeKeyThroughDatetime2", From("ChDt", "RefDt", "dbo.MidDateTime2"), Chain.Replace("cb", "b"));
        yield return Silent("DatetimeKeyThroughDate", From("ChDt", "RefDt", "dbo.MidDate"), Chain.Replace("cb", "b"));
    }

    internal static readonly ShapeCase[] Cases = [.. SelfReferencing(), .. Shapes(), .. MiddleSources(), .. OuterJoins(), .. MiddleTypes()];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var shape in Cases)
        {
            data.Add(shape.Join.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsEachFanningJoinShapeOnceAndNoOtherOnBothServers(string name)
    {
        var shape = Cases.Single(c => c.Join.Name == name);

        await PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(shape.Join, fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<PartialCompositeForeignKeyJoinFinding>()
                .Count(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, shape.Join.Procedure));
            Assert.True(shape.Findings == findings, $"{name} on {server.Label}: the scanner reported {findings} finding(s), expected {shape.Findings}.");
        }
    }
}
