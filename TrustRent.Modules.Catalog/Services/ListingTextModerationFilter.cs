using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TrustRent.Modules.Catalog.Services;

/// <summary>
/// Deterministic keyword/heuristic filter for discriminatory text in listing free-text fields
/// (title, description, furnished description).
/// CC art. 1067.º-A (added by Lei 13/2019) and Lei 93/2017 forbid discriminatory restrictions or
/// preferences in rental advertisements based on: sex, ancestry, ethnic origin, nationality,
/// language, religion, political/ideological beliefs, gender, sexual orientation, age, disability.
/// Restrictions on non-protected grounds (e.g. "no pets" / "sem animais", "não fumadores") are allowed.
/// </summary>
public static class ListingTextModerationFilter
{
    // Protected-group terms (matched after accent/case normalization).
    private const string PortugueseProtectedGroups =
        "portugues(?:es|a|as)?|estrangeir[oa]s?|imigrantes?|refugiad[oa]s?|brasileir[oa]s?|african[oa]s?|" +
        "angolan[oa]s?|chines(?:es|a|as)?|ucranian[oa]s?|indian[oa]s?|" +
        "muculman[oa]s?|catolic[oa]s?|crista[oa]s?|judeus?|judias?|hindus?|evangelic[oa]s?|" +
        "gays?|lesbicas?|trans(?:sexual(?:es)?)?|homossexuais?|heterossexuais?|" +
        "homens|mulheres|estudantes|idos[oa]s?|jovens?|deficientes?|negros?|brancos?|ciganos?|cegos?|surdos?";

    private const string EnglishProtectedGroups =
        "students|foreigners?|immigrants?|refugees?|muslims?|christians?|jews?|gays?|lesbians?|trans|men|women|" +
        "elderly|seniors?|disabled|blacks?|whites?|gypsies?";

    private const string ProtectedGroups = $"{PortugueseProtectedGroups}|{EnglishProtectedGroups}";

    // Restriction/preference contexts that turn a protected-group mention into discrimination.
    // Bare "no"/"not" are excluded here because PT "no" ("em + o") causes false positives like "no bairro dos idosos";
    // English "no"/"not" are matched separately against English protected-group terms.
    private const string Restrictions =
        "sem|proibid[oa]s?|excluind[oa]|excluid[oa]s?|apenas|somente|exclusivamente|" +
        "nao\\s+(?:aceito|aceita|aceitamos|arrendo|alugo|alugamos|recebo|recebemos|admito|admitimos|rento|rent)|" +
        "so\\s+(?:para|aceito|aceita|arrendo|alugo|recebo|admito)|prefere-?se|preferencia|" +
        "reservad[oa]\\s+(?:a|para)|destinad[oa]\\s+(?:a|para)|" +
        "only|without|banned|excluded|prefers?|preferred|reserved\\s+for|intended\\s+for|" +
        "does\\s+not\\s+accept|not\\s+renting\\s+to|not\\s+welcome";

    private static readonly Regex RestrictionBeforeGroupRegex = new(
        $"\\b(?:{Restrictions})\\b(?:\\s+\\w+){{0,2}}?\\s+\\b(?:{ProtectedGroups})\\b",
        RegexOptions.Compiled);

    private static readonly Regex EnglishNoBeforeGroupRegex = new(
        $"\\b(?:no|not)\\b(?:\\s+\\w+){{0,2}}?\\s+\\b(?:{EnglishProtectedGroups})\\b",
        RegexOptions.Compiled);

    private static readonly Regex GroupBeforeRestrictionRegex = new(
        $"\\b(?:{ProtectedGroups})\\b\\s+(?:only|apenas|somente|exclusivamente)\\b",
        RegexOptions.Compiled);

    // Explicit age limits in advertisements.
    private static readonly Regex AgeLimitRegex = new(
        "\\b(?:idade\\s+(?:maxima|limite)|maximum\\s+age|max\\.?\\s+age)\\b",
        RegexOptions.Compiled);

    private static readonly Regex[] Patterns =
    {
        RestrictionBeforeGroupRegex,
        EnglishNoBeforeGroupRegex,
        GroupBeforeRestrictionRegex,
        AgeLimitRegex
    };

    /// <summary>
    /// Checks listing text fields for discriminatory patterns.
    /// Returns true (with a pt-PT reason citing the law) when the listing must be held from publication.
    /// </summary>
    public static bool TryFlag(string? title, string? description, string? furnishedDescription, out string reason)
    {
        var fields = new[] { title, description, furnishedDescription };
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;

            var normalized = Normalize(field);
            foreach (var pattern in Patterns)
            {
                var match = pattern.Match(normalized);
                if (match.Success)
                {
                    reason =
                        $"O texto do anúncio contém uma expressão potencialmente discriminatória: «{match.Value.Trim()}». " +
                        "Restrições ou preferências baseadas em sexo, origem étnica, nacionalidade, língua, religião, " +
                        "convicções políticas ou ideológicas, género, orientação sexual, idade ou deficiência são proibidas " +
                        "em anúncios de arrendamento (art. 1067.º-A do Código Civil, Lei 13/2019). " +
                        "Revê o título, a descrição e a descrição do mobiliário para publicar o anúncio.";
                    return true;
                }
            }
        }

        reason = string.Empty;
        return false;
    }

    // Lowercase and strip diacritics so "só para", "não aceito" and "muculmanos" match accent-free patterns.
    private static string Normalize(string text)
    {
        var formD = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(capacity: formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                builder.Append(ch);
        }
        return builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}
