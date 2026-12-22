namespace SilentScan.Core.Optimizer.Ir;

public interface IExpressionMatchEnvironment : IEngineErrorSink
{
    long AvailableStackBytes { get; }

    bool MatchesAnyTree(BoundOperator pattern);

    bool MatchesAnyOperator(BoundOperator pattern);

    bool MatchesRemainingChildren(BoundOperator patternChild);

    bool MatchesOperator(BoundOperator pattern, BoundOperator candidate);

    byte ComparedByte(BoundOperator subject);

    object? SharedKeyOf(BoundExpression node);

    bool EqualsExactly(BoundOperator first, BoundOperator second);
}

public static class ExpressionPatternMatch
{
    public const int StackExhaustedError = 8621;

    private const long MinimumStackBytes = 0x18000;

    public static bool Matches(BoundExpression pattern, BoundExpression candidate, bool exact, IExpressionMatchEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.AvailableStackBytes < MinimumStackBytes)
        {
            environment.ReportError(StackExhaustedError);
        }

        var subject = pattern.Operator;
        if (!exact)
        {
            if (environment.MatchesAnyTree(subject) || environment.MatchesAnyOperator(subject))
            {
                return true;
            }

            if (!environment.MatchesOperator(subject, candidate.Operator))
            {
                return false;
            }
        }
        else if (!ReferenceEquals(subject, candidate.Operator))
        {
            if (environment.SharedKeyOf(pattern) is { } patternKey && environment.SharedKeyOf(candidate) is { } candidateKey)
            {
                return ReferenceEquals(patternKey, candidateKey);
            }

            if (!environment.EqualsExactly(subject, candidate.Operator))
            {
                return false;
            }
        }

        var candidateByte = environment.ComparedByte(candidate.Operator);
        if (environment.ComparedByte(subject) != candidateByte)
        {
            return false;
        }

        for (var index = 0; index < pattern.Children.Length; index++)
        {
            var child = pattern.Children[index] ?? throw new ArgumentException("A pattern child is missing.", nameof(pattern));
            if (!exact && environment.MatchesRemainingChildren(child.Operator))
            {
                return true;
            }

            if (candidate.Children.Length <= index)
            {
                return false;
            }

            var other = candidate.Children[index] ?? throw new ArgumentException("A candidate child is missing.", nameof(candidate));
            if (!Matches(child, other, exact, environment))
            {
                return false;
            }
        }

        return pattern.Children.Length >= candidate.Children.Length;
    }
}
