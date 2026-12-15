using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed record NoteEvidenceGrant(string UserToken, Guid BucketId, string QuestionHash, long ExpiresAt)
{
    public bool Matches(Guid bucket, string question) => BucketId == bucket &&
        ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
        string.Equals(QuestionHash, NoteEvidenceGrantCodec.HashQuestion(question), StringComparison.Ordinal);
}

// Provider-owned, authenticated encryption; no shared signing authority with Chat or PMR.
// Grants are short-lived read-only capabilities, not refresh tokens or privileged service identities.
public sealed class NoteEvidenceGrantCodec : IDisposable
{
    public const string Prefix = "ng1.";
    public static readonly object ContextKey = new();
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("pika-note:evidence:v1");
    private readonly NoteAskOptions options;
    private readonly byte[]? key;

    public NoteEvidenceGrantCodec(IOptions<NoteAskOptions> settings)
    {
        options = settings.Value;
        if (options.DelegationEnabled)
            key = ReadKey(options);
    }

    private static byte[] ReadKey(NoteAskOptions settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.DelegationKeyFile) && !string.IsNullOrWhiteSpace(settings.DelegationKey))
            throw new InvalidOperationException("Configure only one NoteAsk delegation key source.");
        var value = string.IsNullOrWhiteSpace(settings.DelegationKeyFile) ?
            settings.DelegationKey : File.ReadAllText(settings.DelegationKeyFile).Trim();
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("NoteAsk delegation key is required.");
        var bytes = Convert.FromBase64String(value);
        if (bytes.Length != 32)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidOperationException("NoteAsk delegation key must contain 32 random bytes.");
        }
        return bytes;
    }

    public static bool HasValidKey(NoteAskOptions settings)
    {
        try { var material = ReadKey(settings); CryptographicOperations.ZeroMemory(material); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException) { return false; }
    }

    public static string HashQuestion(string question) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(question.Trim())));

    public string Issue(string userToken, Guid bucket, string question)
    {
        if (key is null || !options.DelegationEnabled)
            throw new NoteAskException(503, "NOTE_EVIDENCE_DELEGATION_DISABLED", "Evidence delegation is disabled.");
        if (bucket == Guid.Empty || !ValidToken(userToken))
            throw new NoteAskException(400, "NOTE_EVIDENCE_DELEGATION_INVALID", "Unsupported credential or scope.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new NoteEvidenceGrant(userToken, bucket, HashQuestion(question),
            DateTimeOffset.UtcNow.AddSeconds(options.DelegationLifetimeSeconds).ToUnixTimeSeconds()));
        try
        {
            var packed = new byte[12 + 16 + payload.Length];
            RandomNumberGenerator.Fill(packed.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(packed.AsSpan(0, 12), payload, packed.AsSpan(28), packed.AsSpan(12, 16), Purpose);
            var grant = Prefix + WebEncoders.Base64UrlEncode(packed);
            if (grant.Length > 8192) throw new NoteAskException(400, "NOTE_EVIDENCE_DELEGATION_INVALID", "Credential exceeds the supported size.");
            return grant;
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    public NoteEvidenceGrant? Open(string grant)
    {
        if (key is null || !options.DelegationEnabled || !grant.StartsWith(Prefix, StringComparison.Ordinal) || grant.Length > 8192) return null;
        byte[]? plain = null;
        try
        {
            var packed = WebEncoders.Base64UrlDecode(grant[Prefix.Length..]);
            if (packed.Length <= 28) return null;
            plain = new byte[packed.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(28), packed.AsSpan(12, 16), plain, Purpose);
            var result = JsonSerializer.Deserialize<NoteEvidenceGrant>(plain);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return result is not null && ValidToken(result.UserToken) && result.BucketId != Guid.Empty &&
                result.QuestionHash is { Length: 64 } && result.ExpiresAt > now &&
                result.ExpiresAt <= now + 120 ? result : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or JsonException) { return null; }
        finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
    }

    private static bool ValidToken(string? value)
    {
        if (value is null || value.Length is < 1 or > 5500 || value.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        foreach (var c in value) if (c <= 32 || c >= 127) return false;
        return true;
    }

    public void Dispose() { if (key is not null) CryptographicOperations.ZeroMemory(key); }
}
