using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class JsonReturningCalls
{
    public static bool ReturnsJson(FunctionCall call) =>
        call.ReturnType.Count == 1 && string.Equals(FragmentTextRenderer.Render(call.ReturnType[0]), "json", StringComparison.OrdinalIgnoreCase);

    public static (string Call, string WithoutReturning)? CallTexts(FunctionCall call)
    {
        if (call.ScriptTokenStream is not { } tokens || call.FirstTokenIndex < 0 || call.LastTokenIndex >= tokens.Count)
        {
            return null;
        }

        var typeFirst = call.ReturnType[0].FirstTokenIndex;
        var typeLast = call.ReturnType[0].LastTokenIndex;
        var keyword = typeFirst - 1;
        while (keyword > call.FirstTokenIndex && tokens[keyword].TokenType == TSqlTokenType.WhiteSpace)
        {
            keyword--;
        }

        if (keyword <= call.FirstTokenIndex || !string.Equals(tokens[keyword].Text, "RETURNING", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var removeFrom = keyword;
        while (removeFrom - 1 > call.FirstTokenIndex && tokens[removeFrom - 1].TokenType == TSqlTokenType.WhiteSpace)
        {
            removeFrom--;
        }

        var whole = string.Concat(Enumerable.Range(call.FirstTokenIndex, call.LastTokenIndex - call.FirstTokenIndex + 1).Select(i => tokens[i].Text));
        var kept = string.Concat(
            Enumerable.Range(call.FirstTokenIndex, call.LastTokenIndex - call.FirstTokenIndex + 1)
                .Where(i => i < removeFrom || i > typeLast)
                .Select(i => tokens[i].Text));
        return (whole, kept);
    }


    internal sealed class Collector(QuerySpecification root, HashSet<string> names) : TSqlFragmentVisitor
    {
        public List<FunctionCall> Calls { get; } = [];

        public override void ExplicitVisit(QuerySpecification node)
        {
            if (ReferenceEquals(node, root))
            {
                base.ExplicitVisit(node);
            }
        }

        public override void Visit(FunctionCall node)
        {
            if (node.FunctionName is { } name && names.Contains(name.Value))
            {
                Calls.Add(node);
            }
        }
    }
}
