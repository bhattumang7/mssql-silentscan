using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SilentScan.Tests.Architecture;

public sealed partial class SolutionIntegrationTests
{
    private const string BaselineName = "solution-integration-baseline.txt";

    private static readonly Lazy<SourceMap> Sources = new(() => SourceMap.Load(SourceRoot()));

    [Fact]
    public void Every_core_file_is_reached_from_the_program() =>
        AssertMatchesBaseline("file ", Sources.Value.UnreachedFiles());

    [Fact]
    public void Every_optimizer_abstraction_has_a_product_implementation() =>
        AssertMatchesBaseline("type ", Sources.Value.UnimplementedAbstractions());

    private static void AssertMatchesBaseline(string prefix, IReadOnlyCollection<string> actual)
    {
        var allowed = File.ReadAllLines(Path.Combine(TestRoot(), BaselineName))
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Select(line => line[prefix.Length..])
            .ToHashSet(StringComparer.Ordinal);
        var added = actual.Where(name => !allowed.Contains(name)).Order(StringComparer.Ordinal).ToList();
        var settled = allowed.Where(name => !actual.Contains(name)).Order(StringComparer.Ordinal).ToList();
        Assert.True(added.Count == 0, $"Not connected to the program: {string.Join(", ", added)}");
        Assert.True(settled.Count == 0, $"Now connected, remove from {BaselineName}: {string.Join(", ", settled)}");
    }

    private static string TestRoot([CallerFilePath] string path = "") =>
        Path.GetDirectoryName(Path.GetDirectoryName(path)!)!;

    private static string SourceRoot() =>
        Path.GetFullPath(Path.Combine(TestRoot(), "..", "..", "src"));

    [GeneratedRegex(@"^(?:public|internal) (?<modifiers>(?:static |sealed |abstract |readonly |partial )*)(?<kind>class|record struct|record|struct|interface|enum) (?<name>\w+)", RegexOptions.Multiline | RegexOptions.ExplicitCapture)]
    private static partial Regex Declaration();

    [GeneratedRegex(@"static [\w<>\[\]?,. ]+ (?<name>\w+)(?:<[^>]*>)?\(\s*this ", RegexOptions.ExplicitCapture)]
    private static partial Regex Extension();

    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    [GeneratedRegex(@"(?:class|record|struct|interface) \w+[^{;:]*:(?<bases>[^{;]*)", RegexOptions.ExplicitCapture)]
    private static partial Regex Inheritance();

    private sealed record SourceFile(string Name, HashSet<string> Words, HashSet<string> Bases)
    {
        public bool IsProgram => Name == "SilentScan.Cli/Program.cs";

        public bool InCore => Name.StartsWith("SilentScan.Core/", StringComparison.Ordinal);

        public bool InOptimizer => Name.Contains("/Optimizer/", StringComparison.Ordinal);
    }

    private sealed record DeclaredType(string Name, SourceFile File, bool IsAbstraction);

    private sealed class SourceMap(List<SourceFile> files, List<DeclaredType> types)
    {
        public static SourceMap Load(string root)
        {
            var files = new List<SourceFile>();
            var types = new List<DeclaredType>();
            foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (name.Contains("/obj/", StringComparison.Ordinal) || name.Contains("/bin/", StringComparison.Ordinal))
                {
                    continue;
                }

                var text = File.ReadAllText(path);
                var bases = Inheritance().Matches(text).SelectMany(match => Words(match.Groups["bases"].Value));
                var file = new SourceFile(name, Words(text).ToHashSet(StringComparer.Ordinal), bases.ToHashSet(StringComparer.Ordinal));
                files.Add(file);
                types.AddRange(Declaration().Matches(text).Select(match => new DeclaredType(match.Groups["name"].Value, file, file.InOptimizer && IsAbstract(match))));
                types.AddRange(Extension().Matches(text).Select(match => new DeclaredType(match.Groups["name"].Value, file, false)));
            }

            return new SourceMap(files, types);
        }

        public List<string> UnreachedFiles()
        {
            var owners = types.ToLookup(type => type.Name, type => type.File, StringComparer.Ordinal);
            var reached = files.Where(file => file.IsProgram).ToHashSet();
            var pending = new Queue<SourceFile>(reached);
            while (pending.TryDequeue(out var file))
            {
                foreach (var target in file.Words.SelectMany(word => owners[word]).Where(reached.Add))
                {
                    pending.Enqueue(target);
                }
            }

            return files.Where(file => file.InCore && !reached.Contains(file)).Select(file => file.Name).ToList();
        }

        public List<string> UnimplementedAbstractions()
        {
            var bases = files.SelectMany(file => file.Bases).ToHashSet(StringComparer.Ordinal);
            return types.Where(type => type.IsAbstraction && !bases.Contains(type.Name)).Select(type => type.Name).Distinct(StringComparer.Ordinal).ToList();
        }

        private static IEnumerable<string> Words(string text) => Word().Matches(text).Select(match => match.Value);

        private static bool IsAbstract(Match match) =>
            match.Groups["kind"].Value == "interface" || match.Groups["modifiers"].Value.Contains("abstract", StringComparison.Ordinal);
    }
}
