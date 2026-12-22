using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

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

    private const int LargestNationalSize = 4000;

    private const int LargestPrecision = 38;

    private const int LargestFloatPrecision = 53;

    private const int LargestInt32Digits = 9;

    public void Compile(IList<ColumnDefinition> columns, bool hasTextImageClause)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var declared = new HashSet<string>(names);
        var regular = 0;
        foreach (var column in columns)
        {
            regular++;
            CompileColumn(column, declared, regular);
        }

        if (hasTextImageClause)
        {
            throw DdlStatementBinder.NotPorted("TextImageOnClause");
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
            state, binder, default, () => throw DdlStatementBinder.NotPorted("AlteredRelation"));
    }

    private void CompileColumn(ColumnDefinition column, HashSet<string> declared, int regular)
    {
        var name = column.ColumnIdentifier.Value;
        if (!TableDefineColumnChecks.ValidateColumnIdAndCount(state, errors, regular, 0, 0, name))
        {
            return;
        }

        state.ColumnCount++;
        if (column.ComputedColumnExpression is not null)
        {
            throw DdlStatementBinder.NotPorted("ComputedColumnCompilation");
        }

        if (!declared.Add(name))
        {
            throw binder.Raise(DuplicateColumn, 3, name, state.TableName);
        }

        var type = ColumnType(column);
        if (column.IdentityOptions is { } identity)
        {
            CompileIdentity(identity, type, name);
        }

        if (column.IsRowGuidCol)
        {
            if (type.Xvt != TdsTypeCode.UniqueIdentifier)
            {
                throw binder.Raise(RowGuidColumnType, 2);
            }

            state.Operation |= TableOperations.HasRowGuidColumn;
        }

        if (type.Xvt == TdsTypeCode.Timestamp)
        {
            if ((state.Facts & TableDefinitionFacts.Timestamp) != 0)
            {
                errors.Raise(false, SecondTimestampColumn, 2, state.TableName, name);
            }

            state.Facts |= TableDefinitionFacts.Timestamp;
        }
    }

    private bool IsLedgerDatabase() =>
        settings.LedgerDatabase ?? throw new NotSupportedException($"The setting {nameof(settings.LedgerDatabase)} has no known value.");

    private static TypeInfo ColumnType(ColumnDefinition column)
    {
        if (column.DataType is SqlDataTypeReference reference
            && ArgumentsResolve(reference)
            && SqlTypeReferenceResolver.Resolve(reference, column.Collation, unsizedStringOrBinaryDefaultLength: 1) is { } resolved
            && (column.Collation is null || resolved.IsStringFamily)
            && SqlTypeInfo.ToOperandType(resolved, null, nullable: true) is { } type)
        {
            return type;
        }

        throw DdlStatementBinder.NotPorted("ColumnTypeResolution");
    }

    private static bool ArgumentsResolve(SqlDataTypeReference reference)
    {
        var parameters = reference.Parameters;
        if (parameters.Count == 0)
        {
            return true;
        }

        var single = parameters.Count == 1;
        return reference.SqlDataTypeOption switch
        {
            SqlDataTypeOption.Char or SqlDataTypeOption.Binary => single && parameters[0] is IntegerLiteral,
            SqlDataTypeOption.VarChar or SqlDataTypeOption.VarBinary => single,
            SqlDataTypeOption.NChar => single && AtMost(parameters[0], LargestNationalSize),
            SqlDataTypeOption.NVarChar => single && (parameters[0] is MaxLiteral || AtMost(parameters[0], LargestNationalSize)),
            SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric => AtMost(parameters[0], LargestPrecision),
            SqlDataTypeOption.Float => single && AtMost(parameters[0], LargestFloatPrecision),
            SqlDataTypeOption.Time or SqlDataTypeOption.DateTime2 or SqlDataTypeOption.DateTimeOffset => single,
            _ => false,
        };
    }

    private static bool AtMost(Literal literal, int largest) =>
        literal is IntegerLiteral
        && int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        && value <= largest;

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
