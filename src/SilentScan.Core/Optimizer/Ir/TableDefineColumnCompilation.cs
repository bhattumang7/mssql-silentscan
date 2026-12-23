using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class TableDefineColumnCompilation(
    DdlStatementBinder binder,
    BindSettings settings,
    StringComparer names,
    TableDefineState state,
    TableDefineErrors errors)
{
    private const char TemporaryPrefix = '#';

    private const int DuplicateColumn = 2705;

    private const int SecondTimestampColumn = 2738;

    private const int SecondIdentityColumn = 2744;

    private const int IdentityColumnType = 2749;

    private const int IdentitySeed = 2752;

    private const int IdentityIncrement = 2753;

    private const int RowGuidColumnType = 2761;

    private const int TextImageWithoutLargeObject = 1709;

    private const int FileStreamWithoutFileStreamColumn = 1716;

    private const int CollationOnType = 447;

    private const int CollationNotForNonNational = 459;

    private const int WidthOnType = 2716;

    private const int SizeAboveTypeMaximum = 2717;

    private const int InvalidDataType = 2724;

    private const int PrecisionAboveMaximum = 2750;

    private const int IdentityPlanState = 0xe;

    private const int TimestampPlanState = 0xf;

    private const int LargestNationalSize = 4000;

    private const int LargestPrecision = 38;

    private const int LargestFloatPrecision = 53;

    private const int LargestInt32Digits = 9;

    public void Compile(
        IList<ColumnDefinition> columns,
        bool hasTextImageClause,
        bool hasFileStreamClause = false,
        DefinedRelation? existing = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var declared = new HashSet<string>(names);
        var computed = new List<(ColumnDefinition Column, int ColumnId)>();
        var regular = state.ColumnCount;
        foreach (var column in columns)
        {
            regular++;
            CompileColumn(column, declared, computed, regular);
        }

        if (hasFileStreamClause)
        {
            throw binder.Raise(FileStreamWithoutFileStreamColumn, 1);
        }

        if (hasTextImageClause && (state.Facts & TableDefinitionFacts.LargeObject) == 0)
        {
            throw binder.Raise(TextImageWithoutLargeObject, 1);
        }

        if (state.TableName[0] != TemporaryPrefix && IsLedgerDatabase())
        {
            throw DdlStatementBinder.NotPorted("LedgerTableDefaults");
        }

        if (columns.Count > 0)
        {
            TableDefineColumnChecks.ValidateColumnIdAndCount(
                state, errors, regular, 0, 0, columns[^1].ColumnIdentifier.Value);
        }

        TableDefineColumnChecks.ValidateTemporalGeneratedColumns(
            state, binder, default, () => existing ?? throw DdlStatementBinder.NotPorted("AlteredRelation"));

        new TableDefineComputedColumnCompilation(binder, names, state).Compile(computed, declared);
    }

    private void CompileColumn(
        ColumnDefinition column,
        HashSet<string> declared,
        List<(ColumnDefinition Column, int ColumnId)> computed,
        int regular)
    {
        var name = column.ColumnIdentifier.Value;
        if (!TableDefineColumnChecks.ValidateColumnIdAndCount(state, errors, regular, 0, 0, name))
        {
            return;
        }

        state.ColumnCount++;
        if (column.ComputedColumnExpression is not null)
        {
            computed.Add((column, state.ColumnCount));
            return;
        }

        if (!declared.Add(name))
        {
            throw binder.Raise(DuplicateColumn, 3, name, state.TableName);
        }

        var defined = DefineColumn(column, name);
        if (column.IdentityOptions is { } identity)
        {
            CompileIdentity(identity, defined.Type, name);
            defined.Identity = true;
            defined.NotForReplication = identity.IsIdentityNotForReplication;
            defined.ForceNotNull();
            state.PlanState = IdentityPlanState;
        }

        if (column.IsRowGuidCol)
        {
            if (defined.Type.Xvt != TdsTypeCode.UniqueIdentifier)
            {
                throw binder.Raise(RowGuidColumnType, 2);
            }

            defined.RowGuid = true;
            state.Operation |= TableOperations.HasRowGuidColumn;
        }

        if (defined.Type.Xvt == TdsTypeCode.Timestamp)
        {
            if ((state.Facts & TableDefinitionFacts.Timestamp) != 0)
            {
                errors.Raise(false, SecondTimestampColumn, 2, state.TableName, name);
            }

            state.Facts |= TableDefinitionFacts.Timestamp;
            state.PlanState = defined.NotNullable ? TimestampPlanState : null;
        }

        if (defined.IsLargeObject)
        {
            state.Facts |= TableDefinitionFacts.LargeObject;
        }

        state.AddColumn(defined);
    }

    private DefinedColumn DefineColumn(ColumnDefinition column, string name)
    {
        var declaredNull = false;
        var declaredNotNull = false;
        foreach (var constraint in column.Constraints.OfType<NullableConstraintDefinition>())
        {
            declaredNull |= constraint.Nullable;
            declaredNotNull |= !constraint.Nullable;
        }

        var nullable = !declaredNotNull && (declaredNull || binder.AnsiNullDefaultOn != false);
        var (sqlType, type) = ColumnType(column, state.ColumnCount, nullable);
        var defined = new DefinedColumn
        {
            Name = name,
            ColumnId = state.ColumnCount,
            Type = type,
            SqlType = sqlType,
            DeclaredNull = declaredNull,
        };
        var notNullByType = !declaredNull && (type.Xvt == TdsTypeCode.Timestamp || IsSysName(column.DataType));
        defined.NullabilityUnknown = !declaredNull && !notNullByType && binder.AnsiNullDefaultOn is null;
        if (declaredNotNull || notNullByType)
        {
            defined.ForceNotNull();
        }

        return defined;
    }

    private bool IsLedgerDatabase() =>
        settings.LedgerDatabase ?? throw new NotSupportedException($"The setting {nameof(settings.LedgerDatabase)} has no known value.");

    private (SqlType Declared, TypeInfo Type) ColumnType(ColumnDefinition column, int ordinal, bool nullable)
    {
        var name = column.ColumnIdentifier.Value;
        switch (column.DataType)
        {
            case SqlDataTypeReference reference:
                CheckCollation(column.Collation, SqlDataTypeMapper.Map(reference.SqlDataTypeOption));
                CheckWidth(reference, ordinal, name);
                break;
            case UserDataTypeReference user when IsSystemTypeName(user.Name):
                CheckUserType(user, column.Collation, ordinal);
                break;
            case XmlDataTypeReference { XmlSchemaCollection: null }:
                CheckCollation(column.Collation, SqlTypeCategory.Xml);
                break;
            default:
                throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
        }

        if (SqlTypeReferenceResolver.Resolve(column.DataType, column.Collation, unsizedStringOrBinaryDefaultLength: 1) is { } resolved
            && SqlTypeInfo.ToOperandType(resolved, column.Collation?.Value, nullable) is { } type)
        {
            return (resolved, type);
        }

        throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
    }

    private static bool IsSysName(DataTypeReference dataType) =>
        dataType is UserDataTypeReference user
        && string.Equals(user.Name.BaseIdentifier.Value, "sysname", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemTypeName(SchemaObjectName name) =>
        (name.SchemaIdentifier is null || string.Equals(name.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase))
        && name.BaseIdentifier.Value.ToUpperInvariant() is "SYSNAME" or "HIERARCHYID" or "GEOMETRY" or "GEOGRAPHY";

    private void CheckUserType(UserDataTypeReference user, Identifier? collation, int ordinal)
    {
        var typeName = user.Name.BaseIdentifier.Value;
        var sysname = string.Equals(typeName, "sysname", StringComparison.OrdinalIgnoreCase);
        CheckCollation(collation, sysname ? SqlTypeCategory.NVarChar : null);
        if (user.Parameters.Count != 0)
        {
            throw binder.Raise(WidthOnType, sysname ? 3 : 1, ordinal, typeName);
        }
    }

    private void CheckCollation(Identifier? collation, SqlTypeCategory? category)
    {
        if (collation is null)
        {
            return;
        }

        switch (category)
        {
            case SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.NText:
                return;
            case SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.Text:
                if (CollationWords.TryGet(collation.Value, out var word) && !binder.CanCollateNonNChar(word))
                {
                    throw binder.Raise(CollationNotForNonNational, 2, collation.Value);
                }

                return;
            default:
                throw binder.Raise(CollationOnType, 1, category?.ToString().ToUpperInvariant());
        }
    }

    private void CheckWidth(SqlDataTypeReference reference, int ordinal, string name)
    {
        var parameters = reference.Parameters;
        if (parameters.Count == 0)
        {
            return;
        }

        var option = reference.SqlDataTypeOption;
        if (option is SqlDataTypeOption.Vector)
        {
            throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
        }

        var exact = option is SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric;
        var temporal = option is SqlDataTypeOption.Time or SqlDataTypeOption.DateTime2 or SqlDataTypeOption.DateTimeOffset;
        if (parameters.Count != 1 && !exact)
        {
            throw binder.Raise(InvalidDataType, temporal ? 5 : 4, name);
        }

        if (exact)
        {
            CheckPrecision(parameters[0], ordinal, LargestPrecision);
        }
        else if (option is SqlDataTypeOption.Float)
        {
            CheckPrecision(parameters[0], ordinal, LargestFloatPrecision);
        }
        else if (option is SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar
            or SqlDataTypeOption.NVarChar or SqlDataTypeOption.Binary or SqlDataTypeOption.VarBinary)
        {
            CheckLength(option, parameters[0], name);
        }
        else if (temporal)
        {
            if (parameters[0] is not IntegerLiteral)
            {
                throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
            }
        }
        else if (parameters[0] is IntegerLiteral)
        {
            throw binder.Raise(WidthOnType, 1, ordinal, reference.Name.BaseIdentifier.Value);
        }
        else
        {
            throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
        }
    }

    private void CheckPrecision(Literal literal, int ordinal, int largest)
    {
        var precision = Width(literal);
        if (precision > largest)
        {
            throw binder.Raise(PrecisionAboveMaximum, 1, ordinal, precision, largest);
        }
    }

    private void CheckLength(SqlDataTypeOption option, Literal literal, string name)
    {
        if (literal is MaxLiteral)
        {
            if (option is SqlDataTypeOption.VarChar or SqlDataTypeOption.NVarChar or SqlDataTypeOption.VarBinary)
            {
                return;
            }

            throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
        }

        var length = Width(literal);
        if (option is SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar && length > LargestNationalSize)
        {
            throw binder.Raise(SizeAboveTypeMaximum, 2, length, "column", name, LargestNationalSize);
        }
    }

    private static int Width(Literal literal) =>
        literal is IntegerLiteral && int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw DdlStatementBinder.NotPorted("ColumnTypeResolution");

    private void CompileIdentity(IdentityOptions options, TypeInfo type, string name)
    {
        var range = IdentityRange(type) ?? throw binder.Raise(IdentityColumnType, 2, name);
        if ((state.Facts & TableDefinitionFacts.Identity) != 0)
        {
            errors.Raise(false, SecondIdentityColumn, 2, state.TableName);
        }

        state.Facts |= TableDefinitionFacts.Identity;
        CheckIdentityValues(options, range, name);
    }

    private static (long Low, long High)? IdentityRange(TypeInfo type) => type.Xvt switch
    {
        TdsTypeCode.TinyInt => (byte.MinValue, byte.MaxValue),
        TdsTypeCode.SmallInt => (short.MinValue, short.MaxValue),
        TdsTypeCode.SqlInt => (int.MinValue, int.MaxValue),
        TdsTypeCode.BigInt => (long.MinValue, long.MaxValue),
        TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric when type.Scale == 0 => DecimalRange(type.Precision),
        _ => null,
    };

    private static (long Low, long High) DecimalRange(int precision)
    {
        if (precision > LargestInt32Digits)
        {
            return (long.MinValue, long.MaxValue);
        }

        var limit = 1L;
        for (var digit = 0; digit < precision; digit++)
        {
            limit *= 10;
        }

        return (1 - limit, limit - 1);
    }

    private void CheckIdentityValues(IdentityOptions options, (long Low, long High) range, string name)
    {
        if (options.IdentitySeed is null && options.IdentityIncrement is null)
        {
            return;
        }

        var seed = IdentityValue(options.IdentitySeed);
        var increment = IdentityValue(options.IdentityIncrement);
        if (increment == 0)
        {
            throw binder.Raise(IdentityIncrement, 2, name);
        }

        if (seed < range.Low || seed > range.High)
        {
            throw binder.Raise(IdentitySeed, 1, name);
        }

        if (increment < range.Low || increment > range.High)
        {
            throw binder.Raise(IdentityIncrement, 1, name);
        }
    }

    private static int IdentityValue(ScalarExpression? expression)
    {
        var negated = expression is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative };
        var operand = expression is UnaryExpression { UnaryExpressionType: not UnaryExpressionType.BitwiseNot } unary
            ? unary.Expression
            : expression;
        if (operand is IntegerLiteral literal
            && int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return negated ? -value : value;
        }

        throw DdlStatementBinder.NotPorted("IdentityValueLoad");
    }
}
