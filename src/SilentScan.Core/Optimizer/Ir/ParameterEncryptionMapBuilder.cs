namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct DeducedVariable(string Name, byte ValueKind, int Ordinal, DeclarationTraits Traits, EncryptionMetadata ClassDescriptor);

public static class ParameterEncryptionMapBuilder
{
    private const byte VariableValueKind = 0x0c;

    public static Dictionary<string, ParameterEncryption> Build(
        IReadOnlyList<DeclaredVariable>? declared,
        IReadOnlyList<DeducedVariable> deduced,
        IEqualityComparer<string> names)
    {
        ArgumentNullException.ThrowIfNull(deduced);
        var map = new Dictionary<string, ParameterEncryption>(names);
        var known = deduced.Select(member => member.Name).ToHashSet(names);
        foreach (var variable in declared ?? [])
        {
            if (!known.Contains(variable.Name))
            {
                map.TryAdd(
                    variable.Name,
                    new ParameterEncryption(variable.Name, variable.Ordinal, EncryptionMetadata.Randomized, (variable.Traits & DeclarationTraits.Parameter) != 0, true));
            }
        }

        foreach (var member in deduced)
        {
            if (member.ValueKind != VariableValueKind)
            {
                continue;
            }

            var isParameter = (member.Traits & (DeclarationTraits.Parameter | DeclarationTraits.ReturnValue)) != 0;
            var flagged = (member.ClassDescriptor.Flags & EncryptionMetadata.FlaggedBit) != 0;
            map[member.Name] = new ParameterEncryption(member.Name, member.Ordinal, member.ClassDescriptor, isParameter, flagged);
        }

        return map;
    }
}
