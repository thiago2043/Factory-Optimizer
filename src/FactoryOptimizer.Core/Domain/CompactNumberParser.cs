using System.Globalization;
using System.Text;

namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Parser e formatador de quantidades numéricas com suporte a notação padrão,
/// notação científica (ex.: 1e6, 2.5E+12) e notação abreviada (K, M, B, T, Qa, Qi... até Ce),
/// além de expressões mistas de dinheiro + recursos (ex.: 1.5M, iron plate:10).
/// </summary>
public static class CompactNumberParser
{
    private static readonly string[] CanonicalSuffixes;
    private static readonly Dictionary<string, int> SuffixExponents;

    static CompactNumberParser()
    {
        var list = new List<string>(102)
        {
            "", "K", "M", "B", "T", "Qa", "Qi", "Sx", "Sp", "Oc", "No",
            "Dc", "Ud", "Dd", "Td", "Qad", "Qid", "Sxd", "Spd", "Ocd", "Nod"
        };

        string[] units = ["", "U", "D", "T", "Qa", "Qi", "Sx", "Sp", "Oc", "No"];
        string[] tens  = ["Vg", "Tg", "Qag", "Qig", "Sxg", "Spg", "Ocg", "Nog"];
        foreach (var ten in tens)
            foreach (var unit in units)
                list.Add(unit + ten);
        list.Add("Ce"); // 10^303

        CanonicalSuffixes = list.ToArray();
        SuffixExponents = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int tier = 1; tier < CanonicalSuffixes.Length; tier++)
            SuffixExponents[CanonicalSuffixes[tier]] = tier * 3;

        // Aliases comuns em jogos incrementais/tycoon
        SuffixExponents["Q"]    = 15;
        SuffixExponents["Qd"]   = 15;
        SuffixExponents["Qn"]   = 18;
        SuffixExponents["Non"]  = 30;
        SuffixExponents["Udc"]  = 36;
        SuffixExponents["Ddc"]  = 39;
        SuffixExponents["Tdc"]  = 42;
        SuffixExponents["Qadc"] = 45;
        SuffixExponents["Qidc"] = 48;
        SuffixExponents["Sxdc"] = 51;
        SuffixExponents["Spdc"] = 54;
        SuffixExponents["Ocdc"] = 57;
        SuffixExponents["Nodc"] = 60;
    }

    public static bool IsMoneyKey(string key) =>
        TagSet.NormalizeId(key) is "money" or "dinheiro" or "cash" or "$";

    /// <summary>
    /// Faz parsing de um número não-negativo aceitando decimal (. ou ,),
    /// notação científica (1e6, 2.5e-2) e sufixos abreviados (K, M, B, T, Qa, Qi...).
    /// </summary>
    public static bool TryParse(string? raw, out double value, bool allowZero = true)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string cleaned = raw.Trim();
        if (cleaned.StartsWith('$')) cleaned = cleaned[1..].Trim();
        if (cleaned.Length == 0) return false;

        // 1. Tenta decimal ou notação científica direta (ex.: 1500, 1.5e6, 2,5e-3)
        if (TryParseFloatWithOptionalComma(cleaned, out double direct))
        {
            if (!double.IsFinite(direct) || direct < 0.0 || (!allowZero && direct <= 0.0))
                return false;
            value = direct;
            return true;
        }

        // 2. Separa prefixo numérico + sufixo de letras no final (ex.: 1.5K, 2,5 M, 10Qa)
        int suffixStart = cleaned.Length;
        while (suffixStart > 0 && char.IsLetter(cleaned[suffixStart - 1]))
            suffixStart--;

        if (suffixStart == cleaned.Length || suffixStart == 0)
            return false;

        string suffix = cleaned[suffixStart..];
        string numberPart = cleaned[..suffixStart].Trim();
        if (numberPart.Length == 0 || !SuffixExponents.TryGetValue(suffix, out int exp))
            return false;

        if (!TryParseFloatWithOptionalComma(numberPart, out double mantissa))
            return false;

        double scaled = mantissa * Math.Pow(10.0, exp);
        if (!double.IsFinite(scaled) || scaled < 0.0 || (!allowZero && scaled <= 0.0))
            return false;

        value = scaled;
        return true;
    }

    private static bool TryParseFloatWithOptionalComma(string s, out double result)
    {
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
            return true;

        if (s.Contains(',') && !s.Contains('.') && s.Count(c => c == ',') == 1)
        {
            return double.TryParse(
                s.Replace(',', '.'),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out result);
        }

        return false;
    }

    /// <summary>
    /// Interpreta uma expressão de custo/valor que pode conter número puro (= dinheiro),
    /// pares recurso:qtd (com notação científica ou abreviada) ou ambos misturados.
    /// </summary>
    public static (double Money, Dictionary<string, double> Resources) ParseCostExpression(string? raw)
    {
        var resources = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return (0.0, resources);

        string trimmed = raw.Trim();

        // Caso simples: sem ':' e sem ';'/'\n' -> número puro (permite vírgula decimal, ex.: 1,5M)
        if (!trimmed.Contains(':') && !trimmed.Contains(';') && !trimmed.Contains('\n'))
        {
            if (TryParse(trimmed, out double directMoney, allowZero: true))
                return (directMoney, resources);

            throw new FormatException(
                "Valor/custo inválido. Informe apenas um número para dinheiro (ex.: 1500, 1.5K, 2e6) ou pares recurso:qtd separados por vírgula (ex.: 1.5M, plate:10).");
        }

        double money = 0.0;
        var entries = trimmed.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            int sep = entry.IndexOf(':');
            if (sep < 0)
            {
                if (TryParse(entry, out double plainMoney, allowZero: true))
                {
                    money += plainMoney;
                    continue;
                }

                throw new FormatException(
                    $"Trecho inválido '{entry}'. Use um número para dinheiro (ex.: 1.5K, 2e6) ou recurso:quantidade (ex.: iron plate:10).");
            }

            if (sep == 0 || sep == entry.Length - 1)
                throw new FormatException($"Formato inválido '{entry}'. Use recurso:quantidade (ex.: iron plate:2.5K).");

            string key = TagSet.NormalizeId(entry[..sep]);
            string qtyStr = entry[(sep + 1)..].Trim();
            if (!TryParse(qtyStr, out double qty, allowZero: true))
                throw new FormatException($"Quantidade inválida em '{entry}'. Aceita número, notação científica (1e6) ou abreviada (1.5K, 2M, 3B).");

            if (qty <= 0.0) continue;

            if (IsMoneyKey(key))
                money += qty;
            else
                resources[key] = resources.GetValueOrDefault(key) + qty;
        }

        return (money, resources);
    }

    /// <summary>
    /// Formata número de modo compacto para listas e HUD (ex.: 225, 1.5K, 3M, 2.5Qa).
    /// </summary>
    public static string FormatCompact(double value)
    {
        if (!double.IsFinite(value)) return value.ToString(CultureInfo.InvariantCulture);
        double abs = Math.Abs(value);
        if (abs == 0.0) return "0";
        if (abs < 0.01) return value.ToString("0.###e+0", CultureInfo.InvariantCulture);
        if (abs < 1000.0) return value.ToString("0.##", CultureInfo.InvariantCulture);

        int tier = (int)Math.Floor(Math.Log10(abs) / 3.0);
        if (tier >= 1 && tier < CanonicalSuffixes.Length)
        {
            double scaled = value / Math.Pow(10.0, tier * 3);
            if (Math.Abs(Math.Round(scaled, 2)) >= 1000.0 && tier + 1 < CanonicalSuffixes.Length)
            {
                tier++;
                scaled = value / Math.Pow(10.0, tier * 3);
            }
            return scaled.ToString("0.##", CultureInfo.InvariantCulture) + CanonicalSuffixes[tier];
        }

        return value.ToString("0.##e+0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Formata número preservando precisão para edição em campos de texto:
    /// usa decimal puro abaixo de 1M, abreviação exata (ex.: 1.5M, 3Qa) quando limpa,
    /// ou G15 (científica automática) para não perder dígitos.
    /// </summary>
    public static string FormatEditable(double value)
    {
        if (!double.IsFinite(value)) return value.ToString(CultureInfo.InvariantCulture);
        double abs = Math.Abs(value);
        if (abs == 0.0) return "0";

        if (abs >= 1_000_000.0)
        {
            int tier = (int)Math.Floor(Math.Log10(abs) / 3.0);
            if (tier >= 2 && tier < CanonicalSuffixes.Length)
            {
                double mult = Math.Pow(10.0, tier * 3);
                double scaled = value / mult;
                double rounded = Math.Round(scaled, 4);
                if (Math.Abs(rounded * mult - value) <= abs * 1e-12)
                    return rounded.ToString("0.####", CultureInfo.InvariantCulture) + CanonicalSuffixes[tier];
            }
        }

        return value.ToString("G15", CultureInfo.InvariantCulture);
    }

    public static string FormatCostExpression(
        double money,
        IReadOnlyDictionary<string, double>? resources,
        bool emptyWhenZero = true)
    {
        var parts = new List<string>();
        if (money > 0.0)
            parts.Add(FormatEditable(money));

        if (resources is not null)
        {
            foreach (var (k, v) in resources)
            {
                if (v <= 0.0) continue;
                if (IsMoneyKey(k))
                {
                    if (money <= 0.0) parts.Insert(0, FormatEditable(v));
                    continue;
                }
                parts.Add($"{k}:{FormatEditable(v)}");
            }
        }

        if (parts.Count == 0)
            return emptyWhenZero ? "" : "0";

        return string.Join(", ", parts);
    }

    public static string FormatCostSummary(
        double money,
        IReadOnlyDictionary<string, double>? resources,
        bool showZeroMoney = false)
    {
        var parts = new List<string>();
        if (money > 0.0)
            parts.Add($"${FormatCompact(money)}");

        if (resources is not null)
        {
            foreach (var (k, v) in resources)
            {
                if (v <= 0.0) continue;
                parts.Add($"{k}:{FormatCompact(v)}");
            }
        }

        if (parts.Count == 0)
            return showZeroMoney ? "$0" : "";

        return string.Join(" + ", parts);
    }

    public static (double Money, Dictionary<string, double> Others) SplitMoneyFromCosts(
        double baseMoney,
        IReadOnlyDictionary<string, double>? costMap)
    {
        double money = baseMoney;
        var others = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (costMap is not null)
        {
            foreach (var (k, v) in costMap)
            {
                if (v <= 0.0) continue;
                if (IsMoneyKey(k)) money += v;
                else others[k] = others.GetValueOrDefault(k) + v;
            }
        }
        return (money, others);
    }
}