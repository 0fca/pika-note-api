using Microsoft.AspNetCore.Http;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal static class ValidatedUserCredential
{
    private static readonly object Key = new();

    internal static void Set(HttpContext context, string token) => context.Items[Key] = token;

    internal static string? Get(HttpContext? context) =>
        context?.Items[Key] as string;
}
