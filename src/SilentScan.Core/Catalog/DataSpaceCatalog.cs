using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Catalog;

public sealed record CatalogPartitionFunction(string Name, IReadOnlyList<SqlType?> ParameterTypes);

public sealed record CatalogPartitionScheme(string Name, string FunctionName);

public sealed class DataSpaceCatalog
{
    private readonly List<string> filegroups = [];

    private readonly List<CatalogPartitionFunction> functions = [];

    private readonly List<CatalogPartitionScheme> schemes = [];

    public bool Complete { get; set; }

    public void AddFilegroup(string name) => filegroups.Add(name);

    public void AddFunction(CatalogPartitionFunction function) => functions.Add(function);

    public void AddScheme(CatalogPartitionScheme scheme) => schemes.Add(scheme);

    public bool HasFilegroup(string name, StringComparer names) => filegroups.Exists(filegroup => names.Equals(filegroup, name));

    public CatalogPartitionFunction? FindFunction(string name, StringComparer names) => functions.Find(function => names.Equals(function.Name, name));

    public CatalogPartitionScheme? FindScheme(string name, StringComparer names) => schemes.Find(scheme => names.Equals(scheme.Name, name));

    public void Merge(DataSpaceCatalog other)
    {
        ArgumentNullException.ThrowIfNull(other);
        filegroups.InsertRange(0, other.filegroups);
        functions.InsertRange(0, other.functions);
        schemes.InsertRange(0, other.schemes);
        Complete |= other.Complete;
    }
}
