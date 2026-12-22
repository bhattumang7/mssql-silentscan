namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private const int GeometryTypeId = 0x81;

    private const int GeographyTypeId = 0x82;

    private const int HierarchyTypeId = 0x80;

    private const int UnsetCatalogBuiltin = 0x29c;

    private const byte CatalogCoercibility = 2;

    private const int XmlNameCollation = 0x10008;

    private const int KeywordCollation = 0x1008;

    private bool? Catalog(IntrinsicCallbackKind kind) => kind switch
    {
        IntrinsicCallbackKind.XmlQualifiedName => NamedWithCollation(0x7d0, XmlNameCollation),
        IntrinsicCallbackKind.KeywordName => NamedWithCollation(0x100, KeywordCollation),
        IntrinsicCallbackKind.SystemNameCatalogCollation => SystemNameCatalog(),
        IntrinsicCallbackKind.GraphIdentifierFromParts => GraphIdentifier(),
        IntrinsicCallbackKind.UpdatedColumns => UpdatedColumns(),
        IntrinsicCallbackKind.SpatialGeography => SystemTypeResult(GeographyTypeId),
        IntrinsicCallbackKind.SpatialGeometry => SystemTypeResult(GeometryTypeId),
        IntrinsicCallbackKind.PathLocator => PathLocator(),
        IntrinsicCallbackKind.NewFileStreamValue => NewFileStreamValue(),
        IntrinsicCallbackKind.PathName => PathName(),
        IntrinsicCallbackKind.PhysicalPathName => PhysicalPathName(),
        IntrinsicCallbackKind.ContainerIdentifier => ContainerIdentifier(),
        IntrinsicCallbackKind.NamespacePath => NamespacePath(),
        _ => null,
    };

    private bool NamedWithCollation(int length, int collation)
    {
        SetResultLength(length);
        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, collation);
        return true;
    }

    private void ApplyCatalogCollation()
    {
        if (CatalogCollationBuiltin == UnsetCatalogBuiltin)
        {
            CatalogCollationBuiltin = expression.IntrinsicId;
        }

        if (CatalogCollationSetting != 1)
        {
            if (!CatalogCollationCompareForced && !IsFabricDatabase)
            {
                return;
            }

            if (DatabaseCollationMatchesServer)
            {
                return;
            }
        }

        ResultCoercibility = CatalogCoercibility;
        ResultType = IntrinsicTypeShapes.WithCollation(ResultType, CatalogCollationFromContext);
    }

    private bool SystemNameCatalog()
    {
        SetResultLength(0x100);
        ApplyCatalogCollation();
        return true;
    }

    private bool GraphIdentifier()
    {
        SetResultLength(0x7d0);
        ResultType = IntrinsicTypeShapes.MarkJson(ResultType);
        ApplyCatalogCollation();
        return true;
    }

    private bool UpdatedColumns()
    {
        SetResultLength(0xfa0);
        if (TriggerTarget is not { } target)
        {
            return true;
        }

        if (target.HasColumnMarker)
        {
            SetResultLength(TypeInfo.UnlimitedLength);
        }
        else if (target.ColumnCount > 0x7d00)
        {
            var rounded = unchecked(target.ColumnCount + 7) & 0xfffffff8;
            SetResultLength(rounded <= 0xfa00 ? LargeLength : TypeInfo.UnlimitedLength);
        }

        return true;
    }

    private bool SystemTypeResult(int userTypeId)
    {
        ResultType = IntrinsicTypeShapes.ClearNotNull(SystemType(userTypeId));
        return true;
    }

    private bool PathLocator()
    {
        if (Operand(0).Length != TypeInfo.UnlimitedLength)
        {
            Change(0, IntrinsicTypeShapes.WithLength(Operand(0), TypeInfo.UnlimitedLength), ConvertedBit);
        }

        return SystemTypeResult(HierarchyTypeId);
    }

    private bool NamesFileColumn() =>
        operands[0].IsColumnReference && operands[0].ColumnSupportsFileFunctions;

    private bool NewFileStreamValue()
    {
        if (!NamesFileColumn())
        {
            return Fail(5537, 3);
        }

        ResultType = Operand(0);
        return true;
    }

    private bool PathName()
    {
        if (!FileStreamAvailable)
        {
            return Fail(5592, 3);
        }

        return NamesFileColumn() || Fail(5537, 1);
    }

    private bool PhysicalPathName()
    {
        if (!FileStreamAgentMode && !PhysicalPathTraceEnabled && !TaskContextFlagSet)
        {
            return Fail(5595, 1);
        }

        return NamesFileColumn() || Fail(5537, 2);
    }

    private bool ContainerIdentifier()
    {
        if (!TaskContextFlagSet)
        {
            return Fail(5599, 1);
        }

        return NamesFileColumn() || Fail(5537, 2);
    }

    private bool NamespacePath()
    {
        if (!NamesFileColumn())
        {
            return Fail(33419, 2);
        }

        return LengthThenTrim(TypeInfo.UnlimitedLength);
    }
}
