using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal static class PdfExportHash
{
    internal static string Owner(string issuer, string subject) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(issuer + "\n" + subject)));

    internal static string SavedNote(AuthorizedExportNote note) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { note.Id, note.BucketId, note.Title, note.Type, note.Content })));

    internal static async Task<string> Content(Stream content, CancellationToken cancellationToken) =>
        Convert.ToHexString(await SHA256.HashDataAsync(content, cancellationToken));
}
