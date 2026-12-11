using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify.Catalog;

namespace SilentScan.Live.Catalog;

internal static class DescribedShapeComparer
{
    public static void CompareColumns<TFinding>(
        IReadOnlyList<(string Name, SqlType? Type)> targetColumns,
        IReadOnlyList<DescribedResultColumn> describedColumns,
        bool isVariableTarget,
        Func<string, SqlType?, int, SqlType?, WriteLossKind, TFinding> createFinding,
        List<TFinding> findings)
    {
        if (targetColumns.Count != describedColumns.Count)
        {
            return;
        }

        for (var i = 0; i < targetColumns.Count; i++)
        {
            var (targetName, targetType) = targetColumns[i];
            var describedType = LiveTypeMapper.BuildType(
                describedColumns[i].Column.TypeName, describedColumns[i].Column.MaxLength,
                describedColumns[i].Column.Precision, describedColumns[i].Column.Scale, describedColumns[i].Column.CollationName);

            var kind = WriteLossClassifier.Classify(targetType, describedType, sourceExpression: null, isVariableTarget: isVariableTarget);
            if (kind is null)
            {
                continue;
            }

            findings.Add(createFinding(targetName, targetType, i + 1, describedType, kind.Value));
        }
    }
}
