using System.Text.RegularExpressions;
using FactoryOptimizer.Core.Domain;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>
/// Parser tolerante para listas de inventário digitadas pelo jogador.
/// Aceita formatos como: "T10 Drill: 4", "T10 Smelter x2", "Assembler = 3", separados por vírgula, ponto-e-vírgula ou quebra de linha.
/// </summary>
public static class InventoryTextParser
{
    private static readonly Regex PairPattern = new(
        @"^(?<name>.+?)\s*(?::|=|\bx\s*)\s*(?<qty>\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static Dictionary<string, int> ParseMachineInventory(string? rawText, FactoryCatalog? catalog = null,
        bool requireRegisteredMachines = false)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawText))
            return result;

        var entries = rawText.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rawEntry in entries)
        {
            var entry = rawEntry.Trim().TrimStart('-', '*', '•').Trim();
            var match = PairPattern.Match(entry);
            if (!match.Success || !int.TryParse(match.Groups["qty"].Value, out int qty) || qty <= 0)
            {
                if (requireRegisteredMachines)
                    throw new FormatException($"Informe um nome e uma quantidade inteira positiva em '{rawEntry}'.");
                continue;
            }

            string rawName = match.Groups["name"].Value.Trim();
            string key = ResolveMachineId(rawName, catalog);
            if (requireRegisteredMachines && (catalog is null || !catalog.Machines.ContainsKey(key)))
                throw new FormatException($"Máquina '{rawName}' precisa estar cadastrada.");
            result[key] = checked(result.GetValueOrDefault(key) + qty);
        }

        return result;
    }

    private static string ResolveMachineId(string rawName, FactoryCatalog? catalog)
    {
        string normalized = TagSet.NormalizeId(rawName);
        if (catalog is null) return normalized;

        if (catalog.Machines.ContainsKey(normalized))
            return normalized;

        // Tenta casar pelo DisplayName se o usuário digitou o nome traduzido
        foreach (var m in catalog.Machines.Values)
        {
            if (string.Equals(TagSet.NormalizeId(m.DisplayName), normalized, StringComparison.OrdinalIgnoreCase))
                return m.Id;
        }

        if (catalog.TransportPieces.ContainsKey(normalized))
            return normalized;
        foreach (var piece in catalog.TransportPieces.Values)
            if (string.Equals(TagSet.NormalizeId(piece.DisplayName), normalized, StringComparison.OrdinalIgnoreCase))
                return piece.Id;

        return normalized;
    }
}
