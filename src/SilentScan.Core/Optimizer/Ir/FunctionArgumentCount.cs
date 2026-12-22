namespace SilentScan.Core.Optimizer.Ir;

public static class FunctionArgumentCount
{
    public const int ParametersRequired = 216;

    public const int TooFewArguments = 313;

    public const int TooManyArguments = 8144;

    public static int? FirstError(int declaredParameters, int? suppliedArguments)
    {
        if (suppliedArguments is not { } supplied)
        {
            return ParametersRequired;
        }

        if (supplied < declaredParameters)
        {
            return TooFewArguments;
        }

        return supplied > declaredParameters ? TooManyArguments : null;
    }
}
