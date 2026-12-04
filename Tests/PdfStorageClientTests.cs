using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class PdfStorageClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_service_token", 502)]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_user_token", 401)]
    [InlineData(HttpStatusCode.Unauthorized, "unknown", 502)]
    [InlineData(HttpStatusCode.Forbidden, "user_bucket_denied", 403)]
    [InlineData(HttpStatusCode.NotFound, "export_not_stored", 404)]
    [InlineData(HttpStatusCode.Accepted, "storage_pending", 503)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "identity_unavailable", 503)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "storage_upload_rejected", 503)]
    public async Task StorageFailuresPreserveSafeDiagnosticsWithoutRefreshingUserForServiceErrors(
        HttpStatusCode upstream, string code, int expected)
    {
        var logger = new CapturingLogger<NoteStorageHttpClient>();
        var client = new NoteStorageHttpClient(new ConfigurationBuilder().Build(), null!, logger);
        using var response = new HttpResponseMessage(upstream)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { code, detail = "private-user-token and /private/path" }),
                Encoding.UTF8, "application/json")
        };
        response.Headers.Add("X-Pika-Pdf-Trace", "safe-trace:42");
        var error = await Assert.ThrowsAsync<PdfExportException>(() => client.ReadPdfStorageResponse(response, default));
        Assert.Equal(expected, error.StatusCode);
        Assert.Equal("core_storage_failed", error.Code);
        var log = Assert.Single(logger.Messages);
        Assert.Contains(((int)upstream).ToString(), log);
        Assert.Contains(code, log);
        Assert.Contains("safe-trace:42", log);
        Assert.DoesNotContain("private-user-token", log);
        Assert.DoesNotContain("/private/path", log);
    }

    [Theory]
    [InlineData("html")]
    [InlineData("unknown-code")]
    [InlineData("oversized")]
    public async Task UntrustedErrorBodiesCannotLeakIntoLogsOrImpersonateUserAuthentication(string body)
    {
        var logger = new CapturingLogger<NoteStorageHttpClient>();
        var client = new NoteStorageHttpClient(new ConfigurationBuilder().Build(), null!, logger);
        var payload = body switch
        {
            "html" => "<html>private-token</html>",
            "unknown-code" => "{\"code\":\"private-token\"}",
            _ => JsonSerializer.Serialize(new { code = "invalid_user_token", detail = new string('x', 8192) })
        };
        using var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(payload)
        };
        response.Headers.TryAddWithoutValidation("X-Pika-Pdf-Trace", "https://untrusted.test/private-token");
        var error = await Assert.ThrowsAsync<PdfExportException>(() => client.ReadPdfStorageResponse(response, default));
        Assert.Equal(502, error.StatusCode);
        var log = Assert.Single(logger.Messages);
        Assert.Contains("unknown", log);
        Assert.DoesNotContain("private-token", log);
        Assert.DoesNotContain("untrusted.test", log);
    }

    [Fact]
    public async Task DurableStorageReceiptStillPassesThroughUnchanged()
    {
        var client = new NoteStorageHttpClient(new ConfigurationBuilder().Build(), null!,
            new CapturingLogger<NoteStorageHttpClient>());
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                stored = true, objectPath = "protected-reference", displayName = "note.pdf",
                contentType = "application/pdf", size = 100
            }), Encoding.UTF8, "application/json")
        };
        var receipt = await client.ReadPdfStorageResponse(response, default);
        Assert.True(receipt.Stored);
        Assert.Equal("protected-reference", receipt.ObjectPath);
    }
}
