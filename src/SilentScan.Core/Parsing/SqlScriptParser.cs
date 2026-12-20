using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

using SilentScan.Core.Catalog;

namespace SilentScan.Core.Parsing;

public static class SqlScriptParser
{
    private static readonly Encoding WindowsAnsi = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    public static SqlParseResult ParseText(string sourcePath, string sql) =>
        Parse(sourcePath, sql, initialQuotedIdentifiers: true, compatibilityLevel: null);

    public static SqlParseResult ParseText(string sourcePath, string sql, bool initialQuotedIdentifiers) =>
        Parse(sourcePath, sql, initialQuotedIdentifiers, compatibilityLevel: null);

    public static SqlParseResult ParseText(string sourcePath, string sql, bool initialQuotedIdentifiers, int? compatibilityLevel, bool allowEngineDialectFallback = false) =>
        Parse(sourcePath, sql, initialQuotedIdentifiers, compatibilityLevel, allowEngineDialectFallback);

    public static SqlParseResult ParseFile(string path)
    {
        var text = DecodeFile(path);

        var best = Parse(path, text, initialQuotedIdentifiers: true, compatibilityLevel: null);
        if (best.Errors.Count > 0)
        {
            best = Better(best, Parse(path, text, initialQuotedIdentifiers: false, compatibilityLevel: null));
        }

        return best;
    }

    public static string DecodeFile(string path) => DecodeText(File.ReadAllBytes(path));

    public static IList<TSqlParserToken> Tokenize(
        string sql,
        bool initialQuotedIdentifiers,
        int? compatibilityLevel,
        out IList<ParseError> errors)
    {
        using var reader = new StringReader(sql);
        return CreateParser(compatibilityLevel, initialQuotedIdentifiers).GetTokenStream(reader, out errors);
    }

    private static SqlParseResult Parse(string sourcePath, string sql, bool initialQuotedIdentifiers, int? compatibilityLevel, bool allowEngineDialectFallback = false)
    {
        var result = ParseWithParser(sourcePath, sql, CreateParser(compatibilityLevel, initialQuotedIdentifiers));
        if (result.Errors.Count > 0
            && allowEngineDialectFallback
            && compatibilityLevel is < 180)
        {
            result = Better(result, ParseWithParser(sourcePath, sql, new TSql180Parser(initialQuotedIdentifiers)));
        }

        return result;
    }

    internal static SqlParseResult ParseCatalogText(
        DatabaseCatalog catalog, string sourcePath, string sql, bool initialQuotedIdentifiers = true, int? compatibilityLevel = null) =>
        catalog.ParsedTexts.GetOrAdd(
            (sourcePath, sql, initialQuotedIdentifiers, compatibilityLevel),
            static key => ParseText(key.SourcePath, key.Sql, key.QuotedIdentifiers, key.CompatibilityLevel));

    private static SqlParseResult ParseWithParser(string sourcePath, string sql, TSqlParser parser)
    {
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors) ?? new TSqlScript();
        var unanalyzedBatches = errors.Count > 0 ? FindUnanalyzedBatches(sourcePath, sql, fragment) : [];
        return new SqlParseResult(sourcePath, fragment, errors.ToList(), unanalyzedBatches);
    }

    private static List<UnanalyzedBatch> FindUnanalyzedBatches(string sourcePath, string sql, TSqlFragment fragment)
    {
        if (fragment is not TSqlScript script)
        {
            return [];
        }

        var survivingStarts = script.Batches.Select(b => b.StartOffset).Order().ToArray();
        var countedUpTo = 0;
        var line = 1;
        List<UnanalyzedBatch>? unanalyzed = null;

        foreach (var (start, length, text) in GoBatchSplitter.SplitWithSpans(sql))
        {
            var end = start + length;
            var firstAtOrAfter = Array.BinarySearch(survivingStarts, start);
            var candidate = firstAtOrAfter >= 0 ? firstAtOrAfter : ~firstAtOrAfter;
            if (candidate < survivingStarts.Length && survivingStarts[candidate] < end)
            {
                continue;
            }

            var (kind, name) = DroppedBatchObjectSniffer.Sniff(text);
            line += sql.AsSpan(countedUpTo, start - countedUpTo).Count('\n');
            countedUpTo = start;
            (unanalyzed ??= []).Add(new UnanalyzedBatch(sourcePath, line, kind, name));
        }

        return unanalyzed ?? [];
    }

    private static TSqlParser CreateParser(int? compatibilityLevel, bool initialQuotedIdentifiers) => compatibilityLevel switch
    {
        null => new TSql180Parser(initialQuotedIdentifiers),
        >= 180 => new TSql180Parser(initialQuotedIdentifiers),
        >= 170 => new TSql170Parser(initialQuotedIdentifiers),
        >= 160 => new TSql160Parser(initialQuotedIdentifiers),
        >= 150 => new TSql150Parser(initialQuotedIdentifiers),
        >= 140 => new TSql140Parser(initialQuotedIdentifiers),
        >= 130 => new TSql130Parser(initialQuotedIdentifiers),
        >= 120 => new TSql120Parser(initialQuotedIdentifiers),
        >= 110 => new TSql110Parser(initialQuotedIdentifiers),
        _ => new TSql100Parser(initialQuotedIdentifiers),
    };

    private static SqlParseResult Better(SqlParseResult current, SqlParseResult candidate) =>
        candidate.Errors.Count == 0 ? candidate : current;

    private static string DecodeText(byte[] bytes)
    {

        foreach (var candidate in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
        {
            var preamble = candidate.GetPreamble();
            if (preamble.Length > 0 && bytes.AsSpan().StartsWith(preamble))
            {
                return candidate.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
            }
        }

        var utf8Text = Encoding.UTF8.GetString(bytes);
        return utf8Text.Contains('�') ? WindowsAnsi.GetString(bytes) : utf8Text;
    }
}
