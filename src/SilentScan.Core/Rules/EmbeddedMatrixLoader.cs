using System.Text.Json;

namespace SilentScan.Core.Rules;

internal static class EmbeddedMatrixLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static TDocument Load<TDocument>(string fileName)
    {
        var assembly = typeof(EmbeddedMatrixLoader).Assembly;
        var resourceName = $"{assembly.GetName().Name}.Rules.{fileName}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found - the matrix data is missing from the build.");

        return JsonSerializer.Deserialize<TDocument>(stream, JsonOptions)
            ?? throw new InvalidOperationException($"{fileName} deserialized to null.");
    }
}
