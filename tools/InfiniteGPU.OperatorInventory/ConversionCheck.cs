using InfiniteGPU.Compute.Operators;

/// <summary>Independent facts from a schema, never an execution or admission policy.</summary>
internal readonly record struct ConversionCheck(string Title, string Evidence, string Action)
{
    internal static ConversionCheck[] Inspect(LibrarySchema schema)
    {
        var facts = new List<ConversionCheck>();
        bool aten = schema.Domain == "aten";
        Attributes("Générateur ou graine", a => aten ? a.Type is "Generator" or "Optional[Generator]" : a.Name == "seed",
            "Conserver le générateur, l’ordre des tirages et la reproductibilité lors d’une reprise.");
        Attributes("Graphe imbriqué", a => !aten && a.Type is "GRAPH" or "GRAPHS",
            "Vérifier les captures, les conditions, l’ordre des itérations et leurs effets.");
        Attributes("Noms de dimensions", a => aten &&
            a.Name is "dim" or "dims" or "name" or "names" or "out_dim" or "source" or "destination" &&
            a.Type is "str" or "List[str]" or "Optional[str]" or "Optional[List[str]]" &&
            (schema.Overload.Contains("name", StringComparison.OrdinalIgnoreCase) ||
                schema.Name is "refine_names" or "rename" or "rename_" or "align_to"),
            "Résoudre les noms en axes et garantir la conservation des métadonnées.");
        Attributes("Appareil indiqué", a => aten && a.Type is "Device" or "Optional[Device]",
            "Respecter la destination demandée avant de choisir un moteur.");
        Attributes("Type scalaire demandé", a => aten && a.Type is "ScalarType" or "Optional[ScalarType]",
            "Vérifier le type explicite ainsi que le type inféré si l’argument est omis.");
        Attributes("Disposition mémoire", a => aten &&
            a.Type is "Layout" or "Optional[Layout]" or "MemoryFormat" or "Optional[MemoryFormat]",
            "Conserver les contraintes de stockage et de disposition du résultat.");

        var mutable = schema.Inputs.Where(p => !p.Out && p.Alias?.Write == true).ToArray();
        if (mutable.Length != 0)
            facts.Add(new("Écriture hors destination", Names(mutable),
                "Préserver chaque entrée modifiée, y compris les statistiques et l’état des optimiseurs."));
        var outputs = schema.Inputs.Where(p => p.Out && p.Alias?.Write == true).ToArray();
        if (outputs.Length > 1)
            facts.Add(new("Destinations multiples", Names(outputs),
                "Établir la forme, le type, l’exclusivité et la correspondance de chaque destination."));
        var sequence = schema.Inputs.Concat(schema.Outputs).Where(p => p.Option == "variadic" ||
            p.List && p.Type.Contains("Tensor", StringComparison.Ordinal)).ToArray();
        if (sequence.Length != 0)
            facts.Add(new("Liste de tenseurs ou port variadique", Names(sequence),
                "Borner l’arité, garder l’ordre et contrôler séparément chaque forme et type."));
        return [.. facts];

        static string Names(IEnumerable<SchemaPort> ports) => string.Join(", ", ports.Select(p => p.Name));

        void Attributes(string title, Func<SchemaAttribute, bool> matches, string action)
        {
            var names = schema.Attributes.Where(matches).Select(a => $"{a.Name} ({a.Type})").ToArray();
            if (names.Length > 0) facts.Add(new(title, string.Join(", ", names), action));
        }
    }
}
