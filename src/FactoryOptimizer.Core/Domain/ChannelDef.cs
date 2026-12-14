namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Definição extensível de um canal de fluxo (além dos 5 padrões: solid, fluid, gas, energy, signal).
/// Permite criar canais como heat, torque, slurry, laser ou mana com cor e regras físicas próprias.
/// </summary>
public sealed class ChannelDef
{
    private static readonly HashSet<string> BuiltinIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "solid", "fluid", "gas", "energy", "signal"
    };

    public string Id { get; }
    public string DisplayName { get; }
    public string ColorHex { get; }
    public bool SupportsGravity { get; }
    public bool IsWireless { get; }
    public bool IsBuiltIn => BuiltinIds.Contains(Id);

    public ChannelDef(
        string id,
        string? displayName = null,
        string colorHex = "#E0AD33",
        bool supportsGravity = false,
        bool isWireless = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = TagSet.NormalizeId(id);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        ColorHex = NormalizeHex(colorHex);
        SupportsGravity = supportsGravity;
        IsWireless = isWireless;
    }

    public static IReadOnlyList<ChannelDef> CreateBuiltIns() => new[]
    {
        new ChannelDef("solid",  "Sólido",  "#E0AD33", supportsGravity: true,  isWireless: false),
        new ChannelDef("fluid",  "Fluido",  "#2494F2", supportsGravity: false, isWireless: false),
        new ChannelDef("gas",    "Gás",     "#8CE0FA", supportsGravity: false, isWireless: false),
        new ChannelDef("energy", "Energia", "#FAD62E", supportsGravity: false, isWireless: false),
        new ChannelDef("signal", "Sinal",   "#EB52C7", supportsGravity: false, isWireless: false)
    };

    private static string NormalizeHex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "#E0AD33";
        var s = raw.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        return (s.Length == 7 || s.Length == 9) ? s.ToUpperInvariant() : "#E0AD33";
    }
}