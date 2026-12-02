using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedForeignKeyRuleId)]
public sealed class UntrustedForeignKeyPairedOracleTests : RuleOracle
{
    private const string Tables = """
        CREATE TABLE dbo.Parent (PK INT NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);
        INSERT INTO dbo.Parent (PK) VALUES (1);
        INSERT INTO dbo.Child (Id, K) VALUES (1, 1);
        GO
        """;

    private const string Untrusted = Tables + "\nALTER TABLE dbo.Child WITH NOCHECK ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (K) REFERENCES dbo.Parent (PK);\nGO\n";

    private const string Trusted = Tables + "\nALTER TABLE dbo.Child ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (K) REFERENCES dbo.Parent (PK);\nGO\n";

    private const string NotTrusted = "foreign-key-added-with-nocheck";

    private const string Statement = "SELECT Id FROM dbo.Child JOIN dbo.Parent ON PK = K;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((UntrustedConstraintFinding)finding) with { ReferencedTableQualifiedName = "dbo.Other" },
        finding => ((UntrustedConstraintFinding)finding) with { ConstraintName = "FK_Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(NotTrusted, Untrusted, Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("foreign-key-trusted", Trusted, Statement), NotTrusted, OwnSetup: true),
    ];
}
