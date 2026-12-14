namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Encapsula normalizaÃ§Ã£o e consulta de tags iniciadas por '@' (ex.: @madeira, @cutter).
/// Evita erros de digitaÃ§Ã£o, espaÃ§os extras e diferenÃ§as entre maiÃºsculas/minÃºsculas.
/// </summary>
public sealed class TagSet
{
    private readonly HashSet<string> _tags;

    public static readonly TagSet Empty = new(Array.Empty<string>());

    public IReadOnlyCollection<string> Values => _tags;

    public TagSet(IEnumerable<string>? tags)
    {
        _tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tags is null) return;

        foreach (var raw in tags)
        {
            var normalized = NormalizeTag(raw);
            if (!string.IsNullOrEmpty(normalized))
                _tags.Add(normalized);
        }
    }

    public bool Contains(string tag)
    {
        var normalized = NormalizeTag(tag);
        return !string.IsNullOrEmpty(normalized) && _tags.Contains(normalized);
    }

    /// <summary>Verifica se um texto representa uma referÃªncia de tag (inicia com '@').</summary>
    public static bool IsTagToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) && token.Trim().StartsWith('@');

    /// <summary>Normaliza qualquer string para o formato canÃ´nico '@nome_da_tag'.</summary>
    public static string NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim().TrimStart('#', '@').Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(clean) ? string.Empty : $"@{clean}";
    }

    /// <summary>Normaliza um identificador comum (item, mÃ¡quina ou receita) para comparaÃ§Ã£o consistente.</summary>
    public static string NormalizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return string.Join(' ', raw.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Avalia se uma entidade (identificada por seu Id e suas Tags) casa com uma referÃªncia
    /// que pode ser um ID exato ou uma tag '@...'.
    /// </summary>
    private static readonly char[] ReferenceOrSeparators = [',', ';', '|', '/'];

    /// <summary>Divide uma expressao de referencia em alternativas OU (separadas por ',', ';', '|' ou '/').</summary>
    public static string[] SplitReferenceAlternatives(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(ReferenceOrSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsAndClause(string clause) =>
        clause.Contains('&') &&
        clause.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(IsTagToken);

    /// <summary>Indica se o token e um seletor (tag '@', composicao '&', ou lista de multiplas alternativas).</summary>
    public static bool IsReferenceSelector(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var alternatives = SplitReferenceAlternatives(token);
        if (alternatives.Length == 0) return false;
        if (alternatives.Length > 1) return true;
        return IsTagToken(alternatives[0]) || IsAndClause(alternatives[0]);
    }

    private static string NormalizeClause(string clause)
    {
        if (IsAndClause(clause))
        {
            var terms = clause.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => IsTagToken(t) ? NormalizeTag(t) : NormalizeId(t))
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return string.Join(" & ", terms);
        }
        return IsTagToken(clause) ? NormalizeTag(clause) : NormalizeId(clause);
    }

    /// <summary>Normaliza uma expressao com um ou mais IDs/@tags (suporta OU via , ; | / e E via &).</summary>
    public static string NormalizeReferenceExpression(string? raw, string separator = ", ")
    {
        var clauses = SplitReferenceAlternatives(raw)
            .Select(NormalizeClause)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return string.Join(separator, clauses);
    }

    /// <summary>Extrai todos os IDs concretos (nao iniciados por '@') presentes em uma expressao de referencia.</summary>
    public static IEnumerable<string> ExtractConcreteIds(string? raw)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alt in SplitReferenceAlternatives(raw))
        {
            string[] atoms = IsAndClause(alt)
                ? alt.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [alt];
            foreach (var atom in atoms)
            {
                if (IsTagToken(atom)) continue;
                var id = NormalizeId(atom);
                if (!string.IsNullOrEmpty(id) && seen.Add(id))
                    yield return id;
            }
        }
    }

    /// <summary>Substitui um ID concreto por outro dentro de uma expressao de referencia sem alterar @tags.</summary>
    public static string ReplaceConcreteIdInExpression(string raw, string oldId, string newId, string separator = " / ")
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "*") return raw;
        bool changed = false;
        var updated = new List<string>();
        foreach (var alt in SplitReferenceAlternatives(raw))
        {
            if (IsAndClause(alt))
            {
                var terms = alt.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(term =>
                    {
                        if (IsTagToken(term)) return NormalizeTag(term);
                        var norm = NormalizeId(term);
                        if (string.Equals(norm, oldId, StringComparison.OrdinalIgnoreCase))
                        {
                            changed = true;
                            return newId;
                        }
                        return norm;
                    })
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (terms.Length > 0) updated.Add(string.Join(" & ", terms));
            }
            else if (IsTagToken(alt))
            {
                var tag = NormalizeTag(alt);
                if (!string.IsNullOrEmpty(tag)) updated.Add(tag);
            }
            else
            {
                var norm = NormalizeId(alt);
                if (string.Equals(norm, oldId, StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    updated.Add(newId);
                }
                else if (!string.IsNullOrEmpty(norm))
                {
                    updated.Add(norm);
                }
            }
        }
        return changed ? string.Join(separator, updated.Distinct(StringComparer.OrdinalIgnoreCase)) : raw;
    }

    private static bool MatchesAtomic(string entityId, TagSet entityTags, string atom)
    {
        if (string.IsNullOrWhiteSpace(atom)) return false;
        if (IsTagToken(atom))
            return entityTags.Contains(atom);
        return string.Equals(NormalizeId(entityId), NormalizeId(atom), StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesReference(string entityId, TagSet entityTags, string referenceToken)
    {
        if (string.IsNullOrWhiteSpace(referenceToken)) return false;

        foreach (var alt in SplitReferenceAlternatives(referenceToken))
        {
            if (IsAndClause(alt))
            {
                var terms = alt.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (terms.Length > 0 && terms.All(term => MatchesAtomic(entityId, entityTags, term)))
                    return true;
            }
            else if (MatchesAtomic(entityId, entityTags, alt))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Filtro declarativo com suporte a Whitelist (permitidos) e Blacklist (bloqueados)
/// aceitando tanto IDs especÃ­ficos quanto tags '@'.
/// </summary>
public sealed class TagFilter
{
    public static readonly TagFilter AllowAll = new(null, null);

    public IReadOnlyList<string> Whitelist { get; }
    public IReadOnlyList<string> Blacklist { get; }

    public TagFilter(IEnumerable<string>? whitelist, IEnumerable<string>? blacklist)
    {
        Whitelist = NormalizeReferences(whitelist);
        Blacklist = NormalizeReferences(blacklist);
    }

    /// <summary>
    /// Regra de avaliaÃ§Ã£o:
    /// 1) Se bater na Blacklist -> bloqueado.
    /// 2) Se Whitelist estiver vazia -> permitido.
    /// 3) Caso contrÃ¡rio -> permitido somente se bater em ao menos uma entrada da Whitelist.
    /// </summary>
    public bool Allows(string entityId, TagSet entityTags)
    {
        foreach (var blocked in Blacklist)
        {
            if (TagSet.MatchesReference(entityId, entityTags, blocked))
                return false;
        }

        if (Whitelist.Count == 0)
            return true;

        foreach (var allowed in Whitelist)
        {
            if (TagSet.MatchesReference(entityId, entityTags, allowed))
                return true;
        }

        return false;
    }

    private static IReadOnlyList<string> NormalizeReferences(IEnumerable<string>? refs)
    {
        if (refs is null) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var raw in refs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var alt in TagSet.SplitReferenceAlternatives(raw))
            {
                var norm = TagSet.NormalizeReferenceExpression(alt, ", ");
                if (!string.IsNullOrEmpty(norm)) list.Add(norm);
            }
        }
        return list;
    }
}