using System.Text.Json;

namespace SilentScan.Core.TypeInference;

public static class WeightlessCodeUnits
{
    private static readonly Dictionary<int, (int First, int Last)[]> RangesByVersion = LoadEmbedded();

    public static bool Contains(int sortVersion, char unit)
    {
        if (!RangesByVersion.TryGetValue(sortVersion, out var ranges))
        {
            return false;
        }

        var low = 0;
        var high = ranges.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (unit < ranges[middle].First)
            {
                high = middle - 1;
            }
            else if (unit > ranges[middle].Last)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<int, (int First, int Last)[]> LoadEmbedded()
    {
        var assembly = typeof(WeightlessCodeUnits).Assembly;
        var resourceName = $"{assembly.GetName().Name}.TypeInference.WeightlessCodeUnits.json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found - the weightless code unit data is missing from the build.");

        var document = JsonSerializer.Deserialize<Dictionary<string, int[][]>>(stream)
            ?? throw new InvalidOperationException("WeightlessCodeUnits.json deserialized to null.");

        return document.ToDictionary(
            entry => int.Parse(entry.Key, System.Globalization.CultureInfo.InvariantCulture),
            entry => entry.Value.Select(range => (range[0], range[1])).ToArray());
    }
}
