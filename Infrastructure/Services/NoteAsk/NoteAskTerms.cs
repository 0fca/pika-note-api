using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public static class NoteAskTerms
{
    private static readonly Regex Tokens = new(
        @"(?<![\p{L}\p{M}\p{Nd}])(?:[0-9a-f]*:[0-9a-f:]+(?:%[\w.-]+)?|\.net|[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*(?:[._-][\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*)*(?:\+\+|#)?)(?![\p{L}\p{M}\p{Nd}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly HashSet<string> Boilerplate = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "from", "with", "by", "as", "at",
        "is", "are", "was", "were", "be", "been", "do", "does", "did", "can", "could", "would", "should",
        "i", "me", "my", "we", "our", "you", "your", "it", "its", "this", "that", "these", "those",
        "what", "which", "where", "when", "how", "why", "who", "please", "find", "show", "tell",
        "about", "any", "all", "have", "has", "there", "note", "notes", "document", "documents", "information",
        "i", "a", "o", "w", "z", "ze", "na", "do", "od", "dla", "po", "pod", "nad", "przez", "oraz",
        "lub", "albo", "czy", "co", "jak", "jaki", "jaka", "jakie", "jakiego", "gdzie", "kiedy", "dlaczego",
        "jest", "są", "był", "była", "było", "być", "to", "ten", "ta", "te", "tego", "tej", "tym",
        "się", "mi", "mnie", "moje", "mój", "moja", "nasze", "proszę", "znajdź", "pokaż", "powiedz",
        "notatka", "notatki", "notatkach", "notatek", "dokument", "dokumenty", "informacje", "informacji",
        "mam", "masz", "mamy", "ma", "sposób", "temat", "dotyczące", "dotyczących"
    };
    private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
    {
        "configuration", "configure", "config", "setup", "setting", "settings", "server", "client", "network",
        "connection", "install", "installation", "example", "code", "error", "problem", "help", "use",
        "konfiguracja", "konfiguracji", "ustawienia", "ustawień", "serwer", "serwera", "klient",
        "sieć", "sieci", "połączenie", "połączenia", "instalacja", "przykład", "kod", "błąd", "problem", "pomoc"
    };

    public static IReadOnlyList<string> Extract(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return Array.Empty<string>();
        var normalized = question.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        return Tokens.Matches(normalized).Select(match => match.Value)
            .Where(term => !Boilerplate.Contains(term))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    // Note discovery is distinct from asking the model to explain or synthesize facts.
    private static readonly Regex DiscoveryPrefix = new(
        @"^(?:(?:please\s+)?(?:find|show)(?:\s+me)?(?:\s+(?:my|the|any|a))?(?:\s+(?:notes?|documents?)(?:\s+about)?)?|(?:is|are)\s+there\s+(?:any\s+)?(?:notes?|documents?)\s+about|do\s+i\s+have\s+(?:any\s+)?(?:notes?|documents?)\s+about|any\s+(?:information|notes?)\s+about|anything\s+about|(?:proszę\s+)?(?:znajdź|pokaż)(?:\s+(?:mi|moje))?(?:\s+notat(?:kę|ki)(?:\s+o)?)?|czy\s+(?:mam|jest|są)\s+notat(?:kę|ka|ki)\s+o)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex AnalyticalPrefix = new(
        @"^(?:(?:please|proszę)\s+)?(?:what|which|where|when|how|why|who|explain|describe|compare|summarize|summarise|analyse|analyze|calculate|list|tell|can|could|would|should|does|do|did|is|are|has|have|give|i\s+(?:need|want)|co|jak|jaki|jaka|jakie|gdzie|kiedy|dlaczego|kto|czy|wyjaśnij|opisz|porównaj|podsumuj|przeanalizuj|oblicz|wymień|powiedz|potrzebuję)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static string? DiscoveryTopic(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return null;
        var normalized = question.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant();
        var prefix = DiscoveryPrefix.Match(normalized);
        if (prefix.Success)
        {
            var topic = normalized[prefix.Length..].Trim().TrimEnd('?').Trim();
            return topic.Length != 0 && !AnalyticalPrefix.IsMatch(topic) && !topic.Contains('?') ? topic : null;
        }
        // Bare search terms are discovery; unrecognized questions are left to inference.
        return !normalized.Contains('?') && !AnalyticalPrefix.IsMatch(normalized) ? normalized : null;
    }

    public static bool IsDiscoveryQuery(string question) => DiscoveryTopic(question) != null;

    // 2 = exact title tokens, 1 = contiguous whole title tokens, 0 = no title match.
    // Do not remove boilerplate from title matching: "backup" is not "backup retention".
    public static int TitleMatchRank(string question, string title)
    {
        var topic = DiscoveryTopic(question);
        if (topic == null || string.IsNullOrWhiteSpace(title)) return 0;
        var query = Tokens.Matches(topic).Select(match => match.Value).ToArray();
        var name = Tokens.Matches(title.Normalize(NormalizationForm.FormC).ToLowerInvariant())
            .Select(match => match.Value).ToArray();
        if (query.Length == 0 || query.Length > name.Length) return 0;
        if (query.SequenceEqual(name, StringComparer.Ordinal)) return 2;
        for (var start = 0; start <= name.Length - query.Length; start++)
            if (query.SequenceEqual(name.Skip(start).Take(query.Length), StringComparer.Ordinal)) return 1;
        return 0;
    }

    // Pass body evidence, not title + body: this lexical check cannot distinguish them.
    // Every query key must occur nearby; generic vocabulary alone proves nothing.
    public static bool IsStrongMatch(string question, string evidence)
    {
        var query = Extract(question).ToArray();
        if (query.Length == 0) return false;
        var specific = query.Where(term => !Generic.Contains(term)).ToArray();
        if (specific.Length == 0 || (specific.Length < 2 && !IsIdentifier(specific[0]))) return false;
        var tokens = Tokens.Matches(evidence.Normalize(NormalizationForm.FormC).ToLowerInvariant())
            .Where(match => query.Contains(match.Value, StringComparer.Ordinal)).ToArray();
        for (var start = 0; start < tokens.Length; start++)
        {
            var nearby = new HashSet<string>(StringComparer.Ordinal);
            for (var end = start; end < tokens.Length && tokens[end].Index - tokens[start].Index <= 300; end++)
                nearby.Add(tokens[end].Value);
            if (query.All(nearby.Contains)) return true;
        }
        return false;
    }

    // Shared evidence retrieval: deterministic lexical and local structure signals.
    // Called only on the already bounded provider shortlist; no model, embedding,
    // extra storage access or change to the authoritative verification path.
    public static int EvidenceMatchRank(string question, string title, string evidence)
    {
        var query = Extract(question).Take(32).ToArray();
        if (query.Length == 0) return 0;
        var titleTerms = Extract(title).ToHashSet(StringComparer.Ordinal);
        var bodyTerms = Extract(evidence).ToHashSet(StringComparer.Ordinal);
        var count = query.Count(term => titleTerms.Contains(term) || bodyTerms.Contains(term));
        if (count == 0) return 0;
        var specific = query.Where(term => !Generic.Contains(term)).ToArray();
        int exact = specific.Count(term => titleTerms.Contains(term) || bodyTerms.Contains(term));
        int literal = specific.Count(term => (IsIdentifier(term) || term.All(char.IsDigit)) &&
            (titleTerms.Contains(term) || bodyTerms.Contains(term)));
        int local = 0;
        foreach (var line in evidence.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var words = Extract(line).ToHashSet(StringComparer.Ordinal);
            int overlap = specific.Count(words.Contains);
            int field = line.IndexOf(':');
            if (field < 0) field = line.IndexOf('=');
            // A key/value line is useful for questions about identifiers and named fields.
            var keys = field > 0 && field <= 80 ? Extract(line[..field]).ToHashSet(StringComparer.Ordinal) : null;
            int keyMatch = keys is not null && specific.Any(keys.Contains) ? 2 : 0;
            local = Math.Max(local, overlap * 2 + keyMatch);
        }
        // Title discovery remains an independent, strongest intentional signal.
        return TitleMatchRank(question, title) * 10000 + exact * 16 + literal * 8 +
            count * 2 + query.Count(titleTerms.Contains) + local;
    }

    private static bool IsIdentifier(string term) =>
        term is "wireguard" or "ipv6" or ".net" or "c++" or "c#"
        || (term.Length >= 3 && term.Any(char.IsDigit) && term.Any(char.IsLetter))
        || (term.Length >= 3 && term.IndexOfAny(new[] { '.', ':', '-', '_', '+', '#' }) >= 0);
}
