using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public static class NoteAskAnswerRules
{
    public static bool Valid(string answer) => !string.IsNullOrWhiteSpace(answer) && answer.Length <= 600
        && !answer.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t'))
        && Regex.Matches(answer, @"[.!?]+(?:\s|$)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)).Count <= 3;

    public static string Language(string question, string? acceptLanguage)
    {
        if (!string.IsNullOrEmpty(acceptLanguage) && acceptLanguage.Length <= 256)
        {
            var supported = acceptLanguage.Split(',').Select(part => part.Trim().Split(';'))
                .Where(parts => parts.Length <= 2)
                .Select(parts => new
                {
                    Language = parts[0].Split('-')[0].ToLowerInvariant(),
                    Quality = parts.Length == 1 ? 1 : parts[1].Trim().StartsWith("q=", StringComparison.Ordinal)
                        && double.TryParse(parts[1].Trim()[2..], System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var q) && q is >= 0 and <= 1 ? q : 0
                })
                .Where(item => item.Language is "pl" or "en" && item.Quality > 0)
                .OrderByDescending(item => item.Quality).FirstOrDefault();
            if (supported != null) return supported.Language;
        }
        return Regex.IsMatch(question, @"[ąćęłńóśźż]|\b(czy|notatk[aię]|znajd[źz])\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)) ? "pl" : "en";
    }

    public static string Uncertain(string language) => language == "pl"
        ? "Nie mogę wiarygodnie potwierdzić wyniku w aktualnie przeszukanym zakresie."
        : "I cannot reliably confirm a result in the currently searched scope.";
    public static string NotFound(string language) => language == "pl"
        ? "Nie znaleziono pasujących notatek w aktualnie przeszukanym zakresie."
        : "No matching notes were found in the currently searched scope.";
}
