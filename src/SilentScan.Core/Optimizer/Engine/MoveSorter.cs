namespace SilentScan.Core.Optimizer.Engine;

public static class MoveSorter
{
    public static void Sort<T>(IList<T> moves, Func<T, (bool Substitution, int Promise)> key)
    {
        ArgumentNullException.ThrowIfNull(moves);
        ArgumentNullException.ThrowIfNull(key);
        for (var position = 0; position < moves.Count - 1; position++)
        {
            var best = position;
            var bestKey = key(moves[position]);
            for (var candidate = position + 1; candidate < moves.Count; candidate++)
            {
                var candidateKey = key(moves[candidate]);
                if (Beats(candidateKey, bestKey))
                {
                    best = candidate;
                    bestKey = candidateKey;
                }
            }

            if (best != position)
            {
                (moves[position], moves[best]) = (moves[best], moves[position]);
            }
        }
    }

    private static bool Beats((bool Substitution, int Promise) candidate, (bool Substitution, int Promise) best) =>
        candidate.Substitution == best.Substitution ? candidate.Promise > best.Promise : candidate.Substitution;
}
