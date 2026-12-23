using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PikaNoteAPI.Domain.ConfirmedActions;

public static class ConfirmedNotePayload
{
    // Match the native action contract and the existing Note title validator.
    public static bool TryRender(string? title, string? content, out string html)
    {
        html = "";
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            if (string.IsNullOrWhiteSpace(title) || title != title.Trim() ||
                utf8.GetByteCount(title) > 120 || title.Any(char.IsControl) ||
                !Regex.IsMatch(title, @"\A[\w\s{,.#[\]:()}@]+\z") ||
                string.IsNullOrWhiteSpace(content) || utf8.GetByteCount(content) > 8192 ||
                content.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                return false;
            html = "<pre>" + WebUtility.HtmlEncode(content) + "</pre>";
            return true;
        }
        catch (EncoderFallbackException) { return false; }
    }
}
