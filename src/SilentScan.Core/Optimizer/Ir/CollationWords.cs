using System.Globalization;
using System.Reflection;

namespace SilentScan.Core.Optimizer.Ir;

public static class CollationWords
{
    private const string ResourceName = "SilentScan.Core.Optimizer.Ir.CollationWords.csv";

    private static readonly Lazy<Dictionary<string, int>> Words = new(Load);

    public static int Count => Words.Value.Count;

    public static bool TryGet(string collationName, out int word) => Words.Value.TryGetValue(collationName, out word);

    private static readonly Lazy<Dictionary<int, string>> Names = new(() =>
        Words.Value.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).Order(StringComparer.Ordinal).First()));

    public static bool TryGetName(int word, out string? collationName) => Names.Value.TryGetValue(word, out collationName);

    private static Dictionary<string, int> Load()
    {
        var words = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing resource {ResourceName}");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            var comma = line.IndexOf(',', StringComparison.Ordinal);
            words[line[..comma]] = int.Parse(line[(comma + 1)..], CultureInfo.InvariantCulture);
        }

        return words;
    }
}
