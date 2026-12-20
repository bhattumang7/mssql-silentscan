using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialSelfReferencingLobModificationRuleId)]
public sealed class SelfReferencingLobModificationPairedOracleTests : RuleOracle
{
    private const string Fired = "self-reading-change-to-lob-data";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "dbo.Missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("VARCHAR(MAX)", "DELETE t FROM dbo.Docs AS t JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Docs GROUP BY Grp) AS s ON s.Grp = t.Grp AND t.Id > s.C"), Statement),
        new("update-of-the-lob-column", Module("VARCHAR(MAX)", "UPDATE t SET Body = 'x' FROM dbo.Docs AS t JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Docs GROUP BY Grp) AS s ON s.Grp = t.Grp"), Statement, Fired),
        new("merge-delete-fed-by-the-same-table", Module("VARCHAR(MAX)", "MERGE dbo.Docs AS t USING (SELECT Grp, COUNT(*) AS C FROM dbo.Docs GROUP BY Grp) AS s ON s.Grp = t.Grp AND t.Id > s.C WHEN MATCHED THEN DELETE"), Statement, Fired),
        new("delete-from-a-table-with-a-text-column", Module("TEXT", "DELETE t FROM dbo.Docs AS t JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Docs GROUP BY Grp) AS s ON s.Grp = t.Grp AND t.Id > s.C"), Statement, Fired),
        new("swap-of-two-lob-columns", Module("VARCHAR(MAX)", "UPDATE d SET Body = d.Note, Note = d.Body FROM dbo.Docs AS d JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Other GROUP BY Grp) AS s ON s.Grp = d.Grp"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("self-reading-change-without-lob-data", Module("VARCHAR(100)", "DELETE t FROM dbo.Docs AS t JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Docs GROUP BY Grp) AS s ON s.Grp = t.Grp AND t.Id > s.C"), Statement), Fired, OwnSetup: true),
        new(new("target-named-again-as-its-own-from-item", Module("VARCHAR(MAX)", "UPDATE dbo.Docs SET Body = 'x' FROM dbo.Docs JOIN (SELECT Grp, COUNT(*) AS C FROM dbo.Other GROUP BY Grp) AS s ON s.Grp = dbo.Docs.Grp"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string body, string statement) =>
        "CREATE TABLE dbo.Docs (Id INT NOT NULL, Grp INT NOT NULL, Body " + body + " NULL, Note " + body + " NULL);\nGO\n"
        + "INSERT INTO dbo.Docs (Id, Grp) SELECT TOP (300000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n"
        + "SELECT Id, Grp INTO dbo.Other FROM dbo.Docs;\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN " + statement + " OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n";
}
