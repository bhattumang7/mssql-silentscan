using System.Xml.Linq;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
public static class ShowPlanXml
{
    public static readonly XNamespace Namespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    public static string? TrimBrackets(string? bracketedIdentifier) =>
        bracketedIdentifier?.Trim('[', ']');
}
