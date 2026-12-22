using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct XmlSchemaKey(ulong Qword8, ushort Word2, uint CollectionWord);

public readonly record struct XmlSchemaEntry(XmlSchemaKey Key, uint Usage, object? Owner, uint OwnerId, bool Typed);

public interface IXmlSchemaRegistry
{
    bool OptionTypesXmlSchemas { get; }

    bool ContainsXmlSchema(XmlSchemaEntry entry);

    void AddXmlSchema(XmlSchemaEntry entry);
}

public interface IXmlConvertEnvironment : IXmlFinalizeEnvironment, IXmlSchemaRegistry, IConvertFoldEnvironment
{
    BoundExpression WrapAsXmlSource(TypeInfo target, BoundExpression source);
}

public static class XmlSchemaUsage
{
    public const byte CollectionUsedBit = 0x80;

    public static bool HasCollection(TypeInfo type) => type.CollectionWord10 != 0;

    public static void Add(QueryBindState query, TypeInfo type, uint usage, object? owner, uint ownerId, bool typed, IXmlSchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(registry);
        if (!HasCollection(type))
        {
            return;
        }

        query.UsageFlags |= CollectionUsedBit;
        var entry = new XmlSchemaEntry(
            new XmlSchemaKey(type.Qword8, type.Word2, type.CollectionWord10),
            usage,
            owner,
            ownerId,
            typed || registry.OptionTypesXmlSchemas);
        if (registry.ContainsXmlSchema(entry))
        {
            return;
        }

        registry.AddXmlSchema(entry);
    }
}

public static class ConvertNodeXmlTransform
{
    private static readonly int[] StringOrBinaryOrdinals =
    [
        ConversionTables.Binary,
        ConversionTables.Char,
        ConversionTables.NChar,
        ConversionTables.VarBinary,
        ConversionTables.VarChar,
        ConversionTables.NVarChar,
    ];

    public static BoundExpression Transform(BoundExpression expr, QueryBindState query, IXmlConvertEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(environment);
        var convert = (ConvertOperator)expr.Operator;
        var target = convert.Type;
        var child = expr.Children[0]!;
        var childIsXml = child.Operator.ClassNo == BoundClassCode.Xml;
        var childType = child.Operator.Type;
        if (TypeInfoEquality.IsEqual(childType, target, true, false, true) && childType.Dword4 == target.Dword4)
        {
            return child.Operator.ClassNo == BoundClassCode.Xml ? child : environment.WrapAsXmlSource(target, child);
        }

        if (!childIsXml)
        {
            XmlSchemaUsage.Add(query, target, 0, null, 0, false, environment);
            if (XmlSchemaUsage.HasCollection(target))
            {
                query.UsageFlags |= XmlSchemaUsage.CollectionUsedBit;
            }

            var folded = ConvertNodeFold.Fold(convert, expr, query, environment);
            return environment.WrapAsXmlSource(target, folded);
        }

        var ordinal = target.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(expr));
        if (StringOrBinaryOrdinals.Contains(ordinal))
        {
            expr.Children[0] = XmlScalarFinalization.Finalize(child, query, 0, environment);
            return expr;
        }

        XmlSchemaUsage.Add(query, target, 0, null, 0, false, environment);
        expr.Children[0] = XmlScalarFinalization.Finalize(child, query, 0, environment);
        return environment.WrapAsXmlSource(target, expr);
    }
}
