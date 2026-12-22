namespace SilentScan.Core.Optimizer.Ir;

public interface IXmlFinalizeEnvironment
{
    int XmlSourceKind(BoundExpression expr);

    BoundExpression FinalizeXmlExpression(BoundExpression expr);
}

public interface IConvertDispatchEnvironment : IXmlFinalizeEnvironment, IXmlConvertEnvironment
{
    BoundExpression TransformPlainConvert(BoundExpression expr);
}

public static class XmlScalarFinalization
{
    private const int FirstSkippedMode = 0x10b;

    public static BoundExpression Finalize(BoundExpression expr, QueryBindState query, int mode, IXmlFinalizeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(environment);
        if (query.HasErrors || expr.Operator.ClassNo != BoundClassCode.Xml || unchecked((uint)(mode - FirstSkippedMode)) <= 1)
        {
            return expr;
        }

        return environment.FinalizeXmlExpression(expr);
    }
}

public static class ConvertNodeDispatch
{
    private const int FinalizedSourceKind = 2;

    public static BoundExpression Transform(BoundExpression expr, QueryBindState query, int mode, IConvertDispatchEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(environment);
        if (query.HasErrors)
        {
            return expr;
        }

        var convert = (ConvertOperator)expr.Operator;
        var child = expr.Children[0]!;
        var xmlPath = false;
        if (child.Operator.ClassNo == BoundClassCode.Xml)
        {
            if (environment.XmlSourceKind(child) == FinalizedSourceKind)
            {
                child = XmlScalarFinalization.Finalize(child, query, mode, environment);
                expr.Children[0] = child;
                xmlPath = child.Operator.ClassNo == BoundClassCode.Xml;
            }
            else
            {
                xmlPath = true;
            }
        }

        if (!xmlPath)
        {
            xmlPath = convert.Type.Xvt == TdsTypeCode.Xml;
        }

        if (!xmlPath || child.Operator.Type.Xvt == TdsTypeCode.UserDefined || convert.Type.Xvt == TdsTypeCode.UserDefined)
        {
            return environment.TransformPlainConvert(expr);
        }

        return ConvertNodeXmlTransform.Transform(expr, query, environment);
    }
}
