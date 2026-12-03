using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public static class FragmentTextRenderer
{
    public static string Render(TSqlFragment fragment)
    {
        var generator = new Sql180ScriptGenerator();
        generator.GenerateScript(fragment, out var script);
        return script.Trim();
    }

    public static string? SourceText(TSqlFragment fragment, int lastTokenIndex) =>
        fragment.ScriptTokenStream is { } tokens && fragment.FirstTokenIndex >= 0 && lastTokenIndex >= fragment.FirstTokenIndex && lastTokenIndex < tokens.Count
            ? string.Concat(Enumerable.Range(fragment.FirstTokenIndex, lastTokenIndex - fragment.FirstTokenIndex + 1).Select(i => tokens[i].Text))
            : null;
}
