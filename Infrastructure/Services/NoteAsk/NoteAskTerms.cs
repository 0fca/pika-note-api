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

    private static bool IsIdentifier(string term) =>
        term is "wireguard" or "ipv6" or ".net" or "c++" or "c#"
        || (term.Length >= 3 && term.Any(char.IsDigit) && term.Any(char.IsLetter))
        || (term.Length >= 3 && term.IndexOfAny(new[] { '.', ':', '-', '_', '+', '#' }) >= 0);
}
