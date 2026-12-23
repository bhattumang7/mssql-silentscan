using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SelfReferencingDmlRuleId)]
public sealed class SelfReferencingDmlPlanOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        CREATE TABLE dbo.HpT (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Code INT NOT NULL, Amount INT NOT NULL, Filler CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_HpT_Code ON dbo.HpT (Code) INCLUDE (ParentId, Amount);
        CREATE TABLE dbo.HpOther (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Code INT NOT NULL, Amount INT NOT NULL, Filler CHAR(100) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.HpHeap (A INT NOT NULL);
        CREATE TABLE dbo.HpChild (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Amount INT NOT NULL);
        CREATE INDEX IX_HpChild_Parent ON dbo.HpChild (ParentId);
        CREATE TABLE dbo.HpUni (Id INT NOT NULL PRIMARY KEY CLUSTERED, UCode INT NOT NULL);
        CREATE UNIQUE INDEX UX_HpUni_UCode ON dbo.HpUni (UCode);
        CREATE TABLE dbo.HpKey (Id INT NOT NULL PRIMARY KEY CLUSTERED, Amount INT NOT NULL);
        CREATE TABLE dbo.HpTree (Id INT NOT NULL PRIMARY KEY CLUSTERED, Code INT NOT NULL UNIQUE, ParentCode INT NULL REFERENCES dbo.HpTree (Code), Amount INT NOT NULL);
        CREATE TABLE dbo.HpComp (A INT NOT NULL, B INT NOT NULL, V INT NOT NULL, PRIMARY KEY CLUSTERED (A, B));
        CREATE PARTITION FUNCTION HpPf (INT) AS RANGE RIGHT FOR VALUES (5000, 100000);
        CREATE PARTITION SCHEME HpPs AS PARTITION HpPf ALL TO ([PRIMARY]);
        CREATE TABLE dbo.HpPart (A INT NOT NULL, V INT NOT NULL, CONSTRAINT PK_HpPart PRIMARY KEY CLUSTERED (A)) ON HpPs (A);
        GO
        INSERT dbo.HpT (Id, ParentId, Code, Amount)
        SELECT TOP (20000) n, n / 2, n % 700, n % 1000 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) x ORDER BY n;
        INSERT dbo.HpOther (Id, ParentId, Code, Amount) SELECT Id, ParentId, Code, Amount FROM dbo.HpT WHERE Id <= 5000;
        INSERT dbo.HpHeap (A) SELECT Code FROM dbo.HpT;
        INSERT dbo.HpChild (Id, ParentId, Amount) SELECT Id, ParentId, Amount FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpT WITH FULLSCAN;
        UPDATE STATISTICS dbo.HpChild WITH FULLSCAN;
        INSERT dbo.HpUni (Id, UCode) SELECT Id, Id FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpUni WITH FULLSCAN;
        UPDATE STATISTICS dbo.HpOther WITH FULLSCAN;
        INSERT dbo.HpKey (Id, Amount) SELECT Id, Amount FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpKey WITH FULLSCAN;
        INSERT dbo.HpTree (Id, Code, ParentCode, Amount) SELECT Id, Id, NULL, Amount FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpTree WITH FULLSCAN;
        CREATE STATISTICS S_HpHeap_A ON dbo.HpHeap (A) WITH FULLSCAN;
        INSERT dbo.HpComp (A, B, V) SELECT Id / 10, Id % 10, Id % 7 FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpComp WITH FULLSCAN;
        INSERT dbo.HpPart (A, V) SELECT Id, Amount FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpPart WITH FULLSCAN;
        """;

    [Theory]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 2;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id = 5;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 50;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 1000;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 10000;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT TOP (10) Id + 100000, ParentId, Code, Amount FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount, Filler) SELECT Id + 100000, ParentId, Code, Amount, Filler FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Code = 5;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpOther;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT TOP (100) A FROM dbo.HpHeap ORDER BY A;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT DISTINCT A FROM dbo.HpHeap;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap GROUP BY A HAVING COUNT(*) > 1;")]
    [InlineData("DELETE TOP (10) FROM dbo.HpT;")]
    [InlineData("DELETE dbo.HpT WHERE Code = 5;")]
    [InlineData("DELETE dbo.HpT WHERE Code < 100;")]
    [InlineData("DELETE dbo.HpT WHERE Id < 100;")]
    [InlineData("DELETE dbo.HpT WHERE Id = 5;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap WHERE A % 3 = 1 OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT DISTINCT A FROM dbo.HpHeap OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("DELETE a FROM dbo.HpT AS a INNER MERGE JOIN dbo.HpT AS b ON b.Id = a.Id WHERE b.Amount > 10;")]
    [InlineData("DELETE a FROM dbo.HpT AS b INNER LOOP JOIN dbo.HpT AS a ON a.Id = b.Id WHERE b.Amount > 10;")]
    [InlineData("DELETE a FROM dbo.HpOther AS o INNER LOOP JOIN dbo.HpT AS a ON a.Id = o.Id WHERE o.Amount > 98;")]
    [InlineData("DELETE a FROM dbo.HpOther AS o INNER LOOP JOIN dbo.HpChild AS a WITH (FORCESEEK, INDEX(IX_HpChild_Parent)) ON a.ParentId = o.Id WHERE o.Amount > 98;")]
    [InlineData("DELETE a FROM dbo.HpT AS a INNER HASH JOIN dbo.HpOther AS o ON o.Id = a.ParentId;")]
    [InlineData("DELETE dbo.HpT WHERE Amount > (SELECT AVG(Amount) FROM dbo.HpT);")]
    [InlineData("UPDATE dbo.HpT SET Filler = 'y' WHERE Id BETWEEN 100 AND 200;")]
    [InlineData("UPDATE dbo.HpT SET Code = Code + 1 FROM dbo.HpT WITH (FORCESEEK, INDEX(IX_HpT_Code)) WHERE Code < 10;")]
    [InlineData("UPDATE dbo.HpT SET Code = Code + 1 FROM dbo.HpT WITH (INDEX(1)) WHERE Amount = 5;")]
    [InlineData("UPDATE dbo.HpT SET Code = 1000 FROM dbo.HpT WITH (FORCESEEK, INDEX(IX_HpT_Code)) WHERE Code = 5;")]
    [InlineData("UPDATE dbo.HpT SET Amount = Amount + 1 FROM dbo.HpT WITH (FORCESEEK, INDEX(IX_HpT_Code)) WHERE Code < 10;")]
    [InlineData("UPDATE dbo.HpUni SET UCode = UCode + 100000 WHERE UCode = 5;")]
    [InlineData("UPDATE dbo.HpUni SET UCode = UCode + 100000 WHERE UCode < 50;")]
    [InlineData("UPDATE dbo.HpKey SET Id = Id + 100000 WHERE Id < 50;")]
    [InlineData("MERGE dbo.HpT AS t USING (SELECT Id + 100 AS Id, ParentId, Code, Amount FROM dbo.HpT) AS s ON t.Id = s.Id WHEN NOT MATCHED THEN INSERT (Id, ParentId, Code, Amount) VALUES (s.Id, s.ParentId, s.Code, s.Amount);")]
    [InlineData("MERGE dbo.HpKey AS t USING dbo.HpChild AS s ON t.Id = s.ParentId WHEN MATCHED THEN UPDATE SET Amount = s.Amount;")]
    [InlineData("MERGE dbo.HpKey AS t USING (SELECT ParentId, MAX(Amount) AS Amount FROM dbo.HpChild GROUP BY ParentId) AS s ON t.Id = s.ParentId WHEN MATCHED THEN UPDATE SET Amount = s.Amount;")]
    [InlineData("MERGE dbo.HpKey AS t USING dbo.HpOther AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Amount = s.Amount WHEN NOT MATCHED THEN INSERT (Id, Amount) VALUES (s.Id, s.Amount);")]
    [InlineData("MERGE dbo.HpKey WITH (HOLDLOCK) AS t USING dbo.HpOther AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Amount = s.Amount WHEN NOT MATCHED THEN INSERT (Id, Amount) VALUES (s.Id, s.Amount);")]
    [InlineData("MERGE dbo.HpKey AS t USING dbo.HpUni AS s ON t.Amount = s.Id WHEN NOT MATCHED THEN INSERT (Id, Amount) VALUES (s.Id + 100000, s.UCode + 1);")]
    [InlineData("MERGE dbo.HpKey AS t USING dbo.HpOther AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE;")]
    [InlineData("UPDATE dbo.HpTree SET ParentCode = Code WHERE Id < 50;")]
    [InlineData("UPDATE dbo.HpTree SET Code = Code + 100000 WHERE Id > 19950;")]
    [InlineData("DELETE dbo.HpTree WHERE Id < 100;")]
    [InlineData("MERGE dbo.HpKey AS t USING (SELECT Id + 100 AS Id, Amount FROM dbo.HpKey) AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Amount = s.Amount;")]
    [InlineData("MERGE dbo.HpKey AS t USING dbo.HpOther AS s ON t.Id = s.Id WHEN MATCHED AND s.Amount > 10 THEN UPDATE SET Amount = s.Amount;")]
    [InlineData("UPDATE dbo.HpKey SET Id = Amount WHERE Amount = 100000;")]
    [InlineData("UPDATE dbo.HpKey SET Id = HpKey.Id WHERE Id < 50;")]
    [InlineData("UPDATE dbo.HpComp SET B = V WHERE V = 3;")]
    [InlineData("UPDATE dbo.HpPart SET A = A + 100000 WHERE A < 50;")]
    public async Task EagerSpoolIsReportedExactlyWhenTheServerAddsOne(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog,
            target: bound.Target);
        var serverPlan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, statement);

        Assert.True(result.Halloween is not null, result.HalloweenDecline ?? result.UnmodeledReason ?? "no decline reason recorded");
        Assert.Equal(SpoolsBelowTheModification(serverPlan), result.Halloween == HalloweenOutcome.EagerSpool);
    }

    private static bool SpoolsBelowTheModification(string plan)
    {
        var modification = XDocument.Parse(plan).Descendants()
            .First(element => IsModification(element) && !element.Descendants().Any(IsModification));
        return modification.Descendants().Any(element => LogicalOperator(element) == "Eager Spool");
    }

    private static bool IsModification(XElement element) => LogicalOperator(element) is "Insert" or "Update" or "Delete" or "Merge";

    private static string? LogicalOperator(XElement element) =>
        element.Name.LocalName == "RelOp" ? element.Attribute("LogicalOp")?.Value : null;
}
