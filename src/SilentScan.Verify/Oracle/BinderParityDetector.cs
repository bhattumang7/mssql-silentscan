using System.Xml.Linq;

namespace SilentScan.Verify.Oracle;

public static class BinderParityDetector
{
    private static readonly XNamespace ShowPlanNs = ShowPlanXml.Namespace;

    public static IReadOnlyList<ResolvedColumnReference> FindAllColumnReferences(string planXml)
    {
        var doc = XDocument.Parse(planXml);

        return doc.Descendants(ShowPlanNs + "ColumnReference")

            .Where(c => !string.IsNullOrEmpty((string?)c.Attribute("Table")))
            .Select(c => new ResolvedColumnReference(
                Database: ShowPlanXml.TrimBrackets((string?)c.Attribute("Database")),
                Schema: ShowPlanXml.TrimBrackets((string?)c.Attribute("Schema")),
                Table: ShowPlanXml.TrimBrackets((string?)c.Attribute("Table")),
                Column: (string?)c.Attribute("Column")))
            .ToList();
    }
}
