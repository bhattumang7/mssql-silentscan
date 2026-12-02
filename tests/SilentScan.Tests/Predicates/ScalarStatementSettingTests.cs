using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Predicates;

public sealed class ScalarStatementSettingTests
{
    private const string Wide = "DECLARE @p DECIMAL(38,10) = 1.2345678901, @q DECIMAL(38,10) = 2.5555555555;";

    [Fact]
    public void EveryFragmentOfAParsedScriptHasAPosition()
    {
        var result = SqlScriptParser.ParseText(
            "test.sql",
            $"SET NUMERIC_ROUNDABORT ON;\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {Wide} IF @p * @q > 0 SELECT 1; BEGIN TRY SELECT @p * @q; END TRY BEGIN CATCH SELECT 1; END CATCH END\nGO\n"
            + $"CREATE TRIGGER dbo.Tr ON dbo.T AFTER INSERT AS BEGIN {Wide} SELECT @p * @q; END");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var visitor = new PositionCollector();
        result.Fragment.Accept(visitor);

        Assert.NotEmpty(visitor.Statements);
        Assert.NotEmpty(visitor.Scalars);
        Assert.All(visitor.Statements.Concat(visitor.Scalars), fragment =>
        {
            Assert.True(fragment.StartOffset >= 0, fragment.GetType().Name);
            Assert.True(fragment.FragmentLength > 0, fragment.GetType().Name);
        });
    }

    private sealed class PositionCollector : TSqlFragmentVisitor
    {
        public List<TSqlFragment> Statements { get; } = [];

        public List<TSqlFragment> Scalars { get; } = [];

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment is TSqlStatement)
            {
                Statements.Add(fragment);
            }
            else if (fragment is ScalarExpression)
            {
                Scalars.Add(fragment);
            }
        }
    }
}
