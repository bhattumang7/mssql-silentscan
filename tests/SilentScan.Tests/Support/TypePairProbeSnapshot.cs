using System.Text.Json;
using System.Text.Json.Serialization;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Support;

internal static class TypePairProbeSnapshot
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly Lazy<IReadOnlyList<TypePairProbeResult>> Loaded = new(Load);

    internal static IReadOnlyList<TypePairProbeResult> Entries => Loaded.Value;

    private static IReadOnlyList<TypePairProbeResult> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "oracle", "TypePairProbes.json");
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<Document>(stream, JsonOptions)?.Entries
            ?? throw new InvalidOperationException("TypePairProbes.json deserialized to null.");
    }

    private sealed record Document(IReadOnlyList<TypePairProbeResult> Entries);
}
