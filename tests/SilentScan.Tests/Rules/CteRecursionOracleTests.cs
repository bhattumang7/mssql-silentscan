using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class CteRecursionOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CteRecursionOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static readonly TypeInfo Int = new(0x38, 0, 4, 0, 0, 0);

    private static readonly TypeInfo BigInt = new(0x7f, 0, 8, 0, 0, 0);

    private static readonly TypeInfo Untyped = new(0x1f, 0, 0, 0, 0, 0);

    private static TypeInfo Decimal(byte precision) => new(0x6a, 0, 9, precision, 2, 0);

    private static CteMember Anchor(params TypeInfo[] types) => new(types.Length, types);

    private static CteMember Recursive(int references, params TypeInfo[] types) => new(types.Length, types) { RecursiveReferences = references };

    private static CteMember RecursiveWithHint(params TypeInfo[] types) => new(types.Length, types) { RecursiveReferences = 1, ReferenceCarriesHints = true };

    private static CteMember With(CteMember member, bool grouped = false, bool distinct = false, bool top = false, bool outer = false, bool pivot = false) =>
        member with { Grouped = grouped, Distinct = distinct, HasTop = top, HasOuterJoin = outer, HasPivot = pivot };

    [Fact]
    public async Task FirstError_AgreesWithTheEngineForEveryRecursiveCteForm()
    {
        var cases = new (string Cte, CteFacts Facts)[]
        {
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WITH (NOLOCK) WHERE n<3)", new([Anchor(Int), RecursiveWithHint(Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WITH (INDEX(0)) WHERE n<3)", new([Anchor(Int), RecursiveWithHint(Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WITH (HOLDLOCK) WHERE n<3)", new([Anchor(Int), RecursiveWithHint(Int)])),
            ("c AS (SELECT 1 n UNION SELECT n+1 FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int)]) { BodyIsUnionAll = false }),
            ("c AS (SELECT 1 n EXCEPT SELECT n+1 FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int)]) { BodyIsUnionAll = false }),
            ("c AS (SELECT n FROM c)", new([Recursive(1, Int)]) { BodyIsUnionAll = false }),
            ("c AS (SELECT n+1 n FROM c WHERE n<3 UNION ALL SELECT 1)", new([Recursive(1, Int), Anchor(Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT a.n+1 FROM c a JOIN c b ON a.n=b.n WHERE a.n<3)", new([Anchor(Int), Recursive(2, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE n<3 UNION ALL SELECT n+10 FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int), Recursive(1, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE n < (SELECT MAX(n) FROM c))", new([Anchor(Int), Recursive(2, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE EXISTS (SELECT 1 FROM c))", new([Anchor(Int), Recursive(2, Int)])),
            ("c(n) AS (SELECT 1 UNION ALL SELECT n+1, 2 FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT CAST(n+1 AS bigint) FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, BigInt)])),
            ("c AS (SELECT CAST(1 AS decimal(9,2)) n UNION ALL SELECT CAST(n+1 AS decimal(10,2)) FROM c WHERE n<3)", new([Anchor(Decimal(9)), Recursive(1, Decimal(10))])),
            ("c AS (SELECT CAST(1 AS int) n UNION ALL SELECT CAST(NULL AS int) FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT NULL FROM c WHERE n<3)", new([Anchor(Int), Recursive(1, Untyped)])),
            ("c AS (SELECT 1 n UNION ALL SELECT MAX(n)+1 FROM c WHERE n<3)", new([Anchor(Int), With(Recursive(1, Int), grouped: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE n<3 GROUP BY n)", new([Anchor(Int), With(Recursive(1, Int), grouped: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT DISTINCT n+1 FROM c WHERE n<3)", new([Anchor(Int), With(Recursive(1, Int), distinct: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT TOP 1 n+1 FROM c)", new([Anchor(Int), With(Recursive(1, Int), top: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT TOP 1 n+1 FROM c GROUP BY n)", new([Anchor(Int), With(Recursive(1, Int), grouped: true, top: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT DISTINCT TOP 1 n+1 FROM c)", new([Anchor(Int), With(Recursive(1, Int), distinct: true, top: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT c.n+1 FROM c LEFT JOIN sys.objects o ON 1=1 WHERE c.n<3)", new([Anchor(Int), With(Recursive(1, Int), outer: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT c.n+1 FROM sys.objects o RIGHT JOIN c ON 1=1 WHERE c.n<3)", new([Anchor(Int), With(Recursive(1, Int), outer: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT DISTINCT c.n+1 FROM sys.objects o LEFT JOIN c ON 1=1)", new([Anchor(Int), With(Recursive(1, Int), distinct: true, outer: true)])),
            ("c AS (SELECT 1 n UNION ALL SELECT n+1 FROM c WHERE n<3 UNION ALL SELECT 5)", new([Anchor(Int), Recursive(1, Int), Anchor(Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT 2 UNION ALL SELECT n+1 FROM c WHERE n<3)", new([Anchor(Int), Anchor(Int), Recursive(1, Int)])),
            ("c AS (SELECT 1 n UNION ALL SELECT MAX(n)+1 FROM c UNION ALL SELECT n+1 FROM c WHERE n<3)", new([Anchor(Int), With(Recursive(1, Int), grouped: true), Recursive(1, Int)])),
            ("c AS (SELECT 1 a), c AS (SELECT 2 a)", new([Anchor(Int)]) { NameRepeatedInList = true }),
        };
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        foreach (var (cte, facts) in cases)
        {
            int? engine = null;
            try
            {
                await using var command = new SqlCommand($"WITH {cte} SELECT * FROM c", connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                engine = exception.Number;
            }

            var tool = CteRecursionCheck.FirstError(facts);
            if (engine != tool)
            {
                mismatches.Add($"{cte}: engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));
    }
}
