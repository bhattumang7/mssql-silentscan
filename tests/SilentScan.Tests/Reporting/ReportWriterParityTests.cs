using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SilentScan.Tests.Reporting;

public sealed partial class ReportWriterParityTests
{
    [Fact]
    public void SarifAndReadableWritersReadTheSameFindingTypes()
    {
        var sarif = FindingTypes("Sarif/SarifReportWriter.cs");
        var readable = FindingTypes("Readable/ReadableScanReportWriter.cs");

        Assert.NotEmpty(sarif);
        Assert.Empty(sarif.Except(readable));
        Assert.Empty(readable.Except(sarif));
    }

    private static HashSet<string> FindingTypes(string writer, [CallerFilePath] string thisFile = "")
    {
        var reporting = Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", "src", "SilentScan.Core", "Reporting");
        return [.. FindCall().Matches(File.ReadAllText(Path.Combine(reporting, writer))).Select(match => match.Groups[1].Value)];
    }

    [GeneratedRegex(@"(?:Find|RuleSummarySection)<(?!TFinding>)(\w+Finding)>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FindCall();
}
