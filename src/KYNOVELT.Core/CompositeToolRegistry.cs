namespace KYNOVELT.Core;

public sealed class CompositeToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, IToolRegistry> owners = new(StringComparer.Ordinal);
    public IReadOnlyList<ToolSchema> Declarations { get; }

    public CompositeToolRegistry(params IToolRegistry[] registries)
    {
        var schemas = new List<ToolSchema>();
        var wireNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var registry in registries)
        {
            foreach (var schema in registry.Declarations)
            {
                if (!owners.TryAdd(schema.Name, registry))
                    throw new ArgumentException($"Duplicate tool '{schema.Name}'.", nameof(registries));
                if (!wireNames.Add(schema.WireName))
                    throw new ArgumentException($"Duplicate wire tool '{schema.WireName}'.", nameof(registries));
                schemas.Add(schema);
            }
        }
        Declarations = schemas.AsReadOnly();
    }

    public ITool Resolve(string name) =>
        owners.TryGetValue(name, out var registry) ? registry.Resolve(name) : throw new RejectedRequest("Unsupported tool.");
}
