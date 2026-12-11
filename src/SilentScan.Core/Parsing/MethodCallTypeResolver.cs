using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Parsing;

public static class MethodCallTypeResolver
{
    public const string XmlRowsetMethodName = "nodes";

    private const int XmlValueUnsizedStringLength = 1;

    private static readonly SqlType HierarchyId = new(SqlTypeCategory.HierarchyId);

    private static readonly SqlType Geometry = new(SqlTypeCategory.Geometry);

    private static readonly SqlType Geography = new(SqlTypeCategory.Geography);

    private static readonly SqlType SpatialFloat = new(SqlTypeCategory.Float);

    private static readonly SqlType SpatialBit = new(SqlTypeCategory.Bit);

    private static readonly SqlType SpatialInt = new(SqlTypeCategory.Int);

    private static readonly SqlType SpatialText = new(SqlTypeCategory.NVarChar, IsMax: true);

    private static readonly SqlType SpatialBinary = new(SqlTypeCategory.VarBinary, IsMax: true);

    private static readonly SqlType SpatialXml = new(SqlTypeCategory.Xml);

    private static readonly HashSet<string> SpatialSelfReturningMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "STBoundary", "STBuffer", "STCentroid", "STConvexHull", "STDifference", "STEnvelope", "STExteriorRing",
        "STGeometryN", "STInteriorRingN", "STIntersection", "STPointN", "STStartPoint", "STEndPoint",
        "STSymDifference", "STUnion", "MakeValid", "Reduce", "BufferWithTolerance", "BufferWithCurves",
        "CurveToLineWithTolerance", "ShortestLineTo", "EnvelopeCenter", "ReorientObject", "RingN",
        "Parse", "STGeomFromText", "STPointFromText", "STLineFromText", "STPolyFromText",
        "STMPointFromText", "STMLineFromText", "STMPolyFromText", "STGeomCollFromText",
        "STGeomFromWKB", "STPointFromWKB", "STLineFromWKB", "STPolyFromWKB",
        "STMPointFromWKB", "STMLineFromWKB", "STMPolyFromWKB", "STGeomCollFromWKB",
        "GeomFromGml", "Point", "Null",
    };

    private static readonly Dictionary<string, SqlType> SpatialScalarMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["STArea"] = SpatialFloat,
        ["STDistance"] = SpatialFloat,
        ["STLength"] = SpatialFloat,
        ["STX"] = SpatialFloat,
        ["STY"] = SpatialFloat,
        ["Z"] = SpatialFloat,
        ["M"] = SpatialFloat,
        ["Lat"] = SpatialFloat,
        ["Long"] = SpatialFloat,
        ["EnvelopeAngle"] = SpatialFloat,
        ["STContains"] = SpatialBit,
        ["STCrosses"] = SpatialBit,
        ["STDisjoint"] = SpatialBit,
        ["STEquals"] = SpatialBit,
        ["STIntersects"] = SpatialBit,
        ["STIsClosed"] = SpatialBit,
        ["STIsEmpty"] = SpatialBit,
        ["STIsRing"] = SpatialBit,
        ["STIsSimple"] = SpatialBit,
        ["STIsValid"] = SpatialBit,
        ["STOverlaps"] = SpatialBit,
        ["STTouches"] = SpatialBit,
        ["STWithin"] = SpatialBit,
        ["Filter"] = SpatialBit,
        ["HasZ"] = SpatialBit,
        ["HasM"] = SpatialBit,
        ["STDimension"] = SpatialInt,
        ["STNumCurves"] = SpatialInt,
        ["STNumGeometries"] = SpatialInt,
        ["STNumInteriorRing"] = SpatialInt,
        ["STNumPoints"] = SpatialInt,
        ["NumRings"] = SpatialInt,
        ["STSrid"] = SpatialInt,
        ["MinDbCompatibilityLevel"] = SpatialInt,
        ["STGeometryType"] = new SqlType(SqlTypeCategory.NVarChar, Length: 4000),
        ["IsValidDetailed"] = new SqlType(SqlTypeCategory.NVarChar, Length: 4000),
        ["STAsText"] = SpatialText,
        ["AsTextZM"] = SpatialText,
        ["ToString"] = SpatialText,
        ["STAsBinary"] = SpatialBinary,
        ["AsBinaryZM"] = SpatialBinary,
        ["Serialize"] = SpatialBinary,
        ["AsGml"] = SpatialXml,
    };

    private static readonly Dictionary<string, SqlType> HierarchyIdMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GetAncestor"] = HierarchyId,
        ["GetDescendant"] = HierarchyId,
        ["GetReparentedValue"] = HierarchyId,
        ["GetRoot"] = HierarchyId,
        ["Parse"] = HierarchyId,
        ["GetLevel"] = new SqlType(SqlTypeCategory.SmallInt),
        ["IsDescendantOf"] = new SqlType(SqlTypeCategory.Bit),
        ["ToString"] = new SqlType(SqlTypeCategory.NVarChar, Length: 4000),
    };

    public static bool HasMethodModel(SqlTypeCategory category) =>
        category is SqlTypeCategory.Xml or SqlTypeCategory.HierarchyId or SqlTypeCategory.Geometry or SqlTypeCategory.Geography;

    public static SqlType? Resolve(SqlType? targetType, string methodName, IList<ScalarExpression> parameters, IReadOnlyDictionary<string, SqlType>? typeAliases) =>
        targetType?.Category switch
        {
            SqlTypeCategory.Xml => ResolveXmlMethod(methodName, parameters, typeAliases),
            SqlTypeCategory.HierarchyId => HierarchyIdMethods.GetValueOrDefault(methodName),
            SqlTypeCategory.Geometry => ResolveSpatialMethod(Geometry, methodName),
            SqlTypeCategory.Geography => ResolveSpatialMethod(Geography, methodName),
            _ => null,
        };

    public static SqlType? ResolveProperty(SqlType? targetType, string propertyName) =>
        targetType?.Category is SqlTypeCategory.Geometry or SqlTypeCategory.Geography
            ? propertyName.ToUpperInvariant() switch
            {
                "LAT" or "LONG" or "Z" or "M" or "STX" or "STY" or "ENVELOPEANGLE" => SpatialFloat,
                "HASZ" or "HASM" => SpatialBit,
                "STSRID" => SpatialInt,
                _ => null,
            }
            : null;

    private static SqlType? ResolveSpatialMethod(SqlType selfType, string methodName) =>
        SpatialSelfReturningMethods.Contains(methodName)
            ? selfType
            : SpatialScalarMethods.GetValueOrDefault(methodName);

    public static SqlType? ResolveTypeName(SchemaObjectName typeName, IReadOnlyDictionary<string, SqlType>? typeAliases) =>
        SqlTypeReferenceResolver.Resolve(new UserDataTypeReference { Name = typeName }, columnCollation: null, typeAliases);

    private static SqlType? ResolveXmlMethod(string methodName, IList<ScalarExpression> parameters, IReadOnlyDictionary<string, SqlType>? typeAliases) =>
        methodName.ToUpperInvariant() switch
        {
            "VALUE" when parameters is [_, StringLiteral typeText] => ParseXmlValueType(typeText.Value, typeAliases),
            "QUERY" => new SqlType(SqlTypeCategory.Xml),
            "EXIST" => new SqlType(SqlTypeCategory.Bit),
            _ => null,
        };

    internal static SqlType? ParseXmlValueType(string typeText, IReadOnlyDictionary<string, SqlType>? typeAliases)
    {
        var dataType = new TSql170Parser(initialQuotedIdentifiers: true).ParseScalarDataType(new StringReader(typeText), out var errors);
        return errors.Count == 0 && dataType is not null
            ? SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, typeAliases, XmlValueUnsizedStringLength)
            : null;
    }
}
