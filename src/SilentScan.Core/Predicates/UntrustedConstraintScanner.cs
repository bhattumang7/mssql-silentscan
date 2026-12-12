using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

public static class UntrustedConstraintScanner
{
    public static IReadOnlyList<UntrustedConstraintFinding> Scan(DatabaseCatalog catalog)
    {
        var findings = new List<UntrustedConstraintFinding>();

        foreach (var check in catalog.CheckConstraints.Where(c => c.IsNotTrusted && !c.IsDisabled))
        {
            var table = catalog.Find(check.TableQualifiedName);
            findings.Add(new UntrustedConstraintFinding(
                UntrustedConstraintFindingKind.CheckConstraint, check.ConstraintName, check.TableQualifiedName,
                table?.SourcePath ?? check.TableQualifiedName, table?.SourceLine ?? 0, NotForReplication: check.IsNotForReplication));
        }

        var untrustedKeys = catalog.ForeignKeys
            .Where(key => key.IsNotTrusted && !key.IsDisabled)
            .GroupBy(key => (key.ParentTableQualifiedName, key.ConstraintName))
            .Select(group => group.First());
        foreach (var key in untrustedKeys)
        {
            var table = catalog.Find(key.ParentTableQualifiedName);
            findings.Add(new UntrustedConstraintFinding(
                UntrustedConstraintFindingKind.ForeignKey, key.ConstraintName, key.ParentTableQualifiedName,
                table?.SourcePath ?? key.ParentTableQualifiedName, table?.SourceLine ?? 0,
                NotForReplication: key.IsNotForReplication,
                ReferencedTableQualifiedName: key.ReferencedTableQualifiedName));
        }

        return
        [
            .. findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.TableQualifiedName, StringComparer.Ordinal)
                .ThenBy(f => f.ConstraintName, StringComparer.Ordinal),
        ];
    }
}
