namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// DefiniÃ§Ã£o imutÃ¡vel e genÃ©rica de uma receita/processo.
/// Suporta:
/// - 0, 1 ou N entradas (vazio = extraÃ§Ã£o/geraÃ§Ã£o primÃ¡ria);
/// - 0, 1 ou N saÃ­das (vazio = incinerador/sink/gerador de recurso operacional);
/// - 0, 1 ou N gastos e geraÃ§Ãµes operacionais (ex.: power, steam, heat).
/// </summary>
public sealed class RecipeDef
{
    public string Id { get; }
    public string DisplayName { get; }
    public double DurationSeconds { get; }
    public string MachineReference { get; }
    public double ExtraPower => OperatingCosts.GetValueOrDefault("power", 0.0);
    public IReadOnlyDictionary<string, double> Inputs { get; }
    public IReadOnlyDictionary<string, double> Outputs { get; }
    public IReadOnlyDictionary<string, double> OperatingCosts { get; }
    public IReadOnlyDictionary<string, double> OperatingOutputs { get; }
    public TagSet Tags { get; }
    public IReadOnlyList<RecipePosition> InputPositions { get; }
    public IReadOnlyDictionary<string, string> OutputPorts { get; }
    public bool PreserveStacks { get; }

    public bool IsExtractionRecipe => Inputs.Count == 0;
    public bool IsSinkRecipe => Outputs.Count == 0;

    public RecipeDef(
        string id,
        double durationSeconds,
        string machineReference,
        IReadOnlyDictionary<string, double>? inputs,
        IReadOnlyDictionary<string, double>? outputs,
        string? displayName = null,
        double extraPower = 0.0,
        IEnumerable<string>? tags = null,
        IReadOnlyDictionary<string, double>? operatingCosts = null,
        IReadOnlyDictionary<string, double>? operatingOutputs = null,
        IEnumerable<RecipePosition>? inputPositions = null,
        IReadOnlyDictionary<string, string>? outputPorts = null,
        bool preserveStacks = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineReference);

        if (durationSeconds <= 0 || !double.IsFinite(durationSeconds) || !double.IsFinite(1 / durationSeconds))
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "A duraÃ§Ã£o da receita deve ser maior que zero.");
        if (extraPower < 0 || !double.IsFinite(extraPower))
            throw new ArgumentOutOfRangeException(nameof(extraPower), "Energia extra nÃ£o pode ser negativa.");

        Id = TagSet.NormalizeId(id);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        DurationSeconds = durationSeconds;
        MachineReference = TagSet.NormalizeReferenceExpression(machineReference, ", ");
        if (string.IsNullOrEmpty(MachineReference))
            throw new ArgumentException("Informe ao menos uma máquina ou @tag válida.", nameof(machineReference));
        Tags = new TagSet(tags);

        Inputs = NormalizeQuantities(inputs, nameof(inputs));
        Outputs = NormalizeQuantities(outputs, nameof(outputs));
        if (preserveStacks && (Inputs.Count == 0 || Outputs.Count == 0 ||
            Inputs.Values.Concat(Outputs.Values).Any(qty => qty > int.MaxValue || qty != System.Math.Truncate(qty))))
            throw new ArgumentException("Para manter pilhas, use quantidades inteiras na entrada e na saída da receita.", nameof(preserveStacks));
        PreserveStacks = preserveStacks;
        InputPositions = (inputPositions ?? []).Select(position => new RecipePosition(
            TagSet.NormalizeId(position.BufferId), NormalizeReference(position.ItemId), position.Quantity)).ToArray();
        if (InputPositions.Any(position => position.BufferId.Length == 0 || position.Quantity <= 0) ||
            InputPositions.Select(position => position.BufferId).Distinct().Count() != InputPositions.Count)
            throw new ArgumentException("Cada posição de entrada deve ser única e exigir uma quantidade inteira positiva.", nameof(inputPositions));
        if (InputPositions.Count > 0)
        {
            var quantities = InputPositions.GroupBy(position => position.ItemId)
                .ToDictionary(group => group.Key, group => group.Sum(position => (double)position.Quantity));
            if (quantities.Count != Inputs.Count || quantities.Any(entry => Inputs.GetValueOrDefault(entry.Key) != entry.Value))
                throw new ArgumentException("As quantidades das posições precisam somar as entradas da receita.", nameof(inputPositions));
            if (Outputs.Any(entry => entry.Value > int.MaxValue || entry.Value != System.Math.Truncate(entry.Value)))
                throw new ArgumentException("Receitas com filas por posição precisam produzir quantidades inteiras.", nameof(outputs));
        }
        OutputPorts = (outputPorts ?? new Dictionary<string, string>())
            .ToDictionary(entry => NormalizeReference(entry.Key), entry => TagSet.NormalizeId(entry.Value), StringComparer.OrdinalIgnoreCase);
        if (OutputPorts.Any(entry => !Outputs.ContainsKey(entry.Key) || entry.Value.Length == 0))
            throw new ArgumentException("Associe portas de saída somente a produtos da receita.", nameof(outputPorts));

        var opCostDict = NormalizeNonNegative(operatingCosts, nameof(operatingCosts));
        if (extraPower > 0 && !opCostDict.ContainsKey("power"))
            opCostDict["power"] = extraPower;
        OperatingCosts = opCostDict;

        OperatingOutputs = NormalizeNonNegative(operatingOutputs, nameof(operatingOutputs));

        if (Inputs.Count == 0 && Outputs.Count == 0 && OperatingOutputs.Count == 0)
            throw new ArgumentException($"A receita '{Id}' precisa definir ao menos uma entrada, saÃ­da ou geraÃ§Ã£o operacional.");
    }

    public bool CanRunIn(MachineDef machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return TagSet.MatchesReference(machine.Id, machine.Tags, MachineReference)
            && machine.AllowedRecipes.Allows(Id, Tags)
            && InputPositions.All(position => machine.Buffers.TryGetValue(position.BufferId, out var buffer)
                && buffer.Capacity >= position.Quantity)
            && OutputPorts.GroupBy(output => output.Value).All(group =>
                machine.Ports.Any(port => port.Id == group.Key && port.Direction != PortDirection.Input &&
                    (port.AcceptsMultipleItems || group.Count(output => !TagSet.IsReferenceSelector(output.Key)) <= 1)));
    }

    public string? GetOutputPort(string itemId, TagSet itemTags) =>
        OutputPorts.GetValueOrDefault(itemId) ??
        OutputPorts.FirstOrDefault(entry => TagSet.MatchesReference(itemId, itemTags, entry.Key)).Value;

    public double CyclesPerSecond(MachineDef machine, double extraSpeedMultiplier = 1.0)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (extraSpeedMultiplier <= 0 || !double.IsFinite(extraSpeedMultiplier))
            throw new ArgumentOutOfRangeException(nameof(extraSpeedMultiplier), "Multiplicador de velocidade deve ser maior que zero.");
        double rate = (machine.SpeedMultiplier * extraSpeedMultiplier) / DurationSeconds;
        if (!double.IsFinite(rate) || rate <= 0)
            throw new ArgumentOutOfRangeException(nameof(machine), "A duração e os multiplicadores precisam resultar em um ritmo positivo e finito.");
        return rate;
    }

    private static string NormalizeReference(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);
        var normalized = TagSet.NormalizeReferenceExpression(raw, " / ");
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("Referência de item ou @tag inválida.", nameof(raw));
        return normalized;
    }

    private static IReadOnlyDictionary<string, double> NormalizeQuantities(
        IReadOnlyDictionary<string, double>? source,
        string paramName)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return dict;

        foreach (var (rawKey, qty) in source)
        {
            if (qty <= 0 || !double.IsFinite(qty))
                throw new ArgumentOutOfRangeException(paramName, $"Quantidade invÃ¡lida ({qty}) para '{rawKey}'.");

            var key = NormalizeReference(rawKey);
            dict[key] = dict.GetValueOrDefault(key) + qty;
        }
        return dict;
    }

    private static Dictionary<string, double> NormalizeNonNegative(
        IReadOnlyDictionary<string, double>? source,
        string paramName)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return dict;

        foreach (var (rawKey, qty) in source)
        {
            if (qty < 0 || !double.IsFinite(qty))
                throw new ArgumentOutOfRangeException(paramName, $"Valor operacional invÃ¡lido ({qty}) para '{rawKey}'.");
            if (qty > 0)
            {
                var key = TagSet.NormalizeId(rawKey);
                dict[key] = dict.GetValueOrDefault(key) + qty;
            }
        }
        return dict;
    }
}
