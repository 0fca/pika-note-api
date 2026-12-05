using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskCoreClientTests
{
    [Fact]
    public async Task ProfileRequestsSeparateServiceAndUserAndKeepTokensOutOfUrls()
    {
        var bucket = Guid.NewGuid();
        using var client = Create(async request =>
        {
            Assert.Equal("service", request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("note-ask", Assert.Single(request.Headers.GetValues("X-Pika-Read-Profile")));
            Assert.DoesNotContain("private-user", request.RequestUri!.ToString());
            if (request.RequestUri.AbsolutePath.EndsWith("ABAN"))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.False(request.Headers.Contains("X-Pika-User-Token"));
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("private-user", json.RootElement.GetProperty("token").GetString());
                Assert.Equal(bucket.ToString("D"), json.RootElement.GetProperty("bids").GetProperty(bucket.ToString("D")).GetString());
                return Json($"{{\"{bucket:D}\":true}}");
            }
            Assert.Equal("private-user", Assert.Single(request.Headers.GetValues("X-Pika-User-Token")));
            return request.RequestUri.AbsolutePath.EndsWith("Buckets")
                ? Json($"[{{\"bucketId\":\"{bucket:D}\",\"encrypted\":false}}]")
                : Json("""{"content":"<p>WireGuard</p>"}""");
        });
        await client.Reader.Authorize("private-user", bucket, default);
        Assert.False(await client.Reader.Encryption("private-user", bucket, default));
        Assert.Equal("<p>WireGuard</p>", await client.Reader.Content("private-user", bucket, "protected", default));
    }

    [Theory]
    [InlineData("{}", 502)]
    [InlineData("[]", 502)]
    [InlineData("false", 502)]
    public async Task IncompleteAuthorizationIsAnUpstreamFailure(string body, int expected)
    {
        using var client = Create(_ => Task.FromResult(Json(body)));
        var error = await Assert.ThrowsAsync<NoteAskException>(() => client.Reader.Authorize("user", Guid.NewGuid(), default));
        Assert.Equal(expected, error.Status);
    }

    [Theory]
    [InlineData(401, "invalid_user_token", 401)]
    [InlineData(401, "invalid_service_token", 502)]
    [InlineData(403, "service_role_required", 502)]
    [InlineData(403, "user_bucket_denied", 403)]
    [InlineData(403, "unknown", 502)]
    [InlineData(404, "unknown", 502)]
    [InlineData(503, "storage_unavailable", 503)]
    [InlineData(504, "read_timeout", 504)]
    [InlineData(429, "read_capacity_exceeded", 429)]
    public async Task CoreErrorsPreserveUserDependencyAndCapacityDistinctions(int status, string code, int expected)
    {
        using var client = Create(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($"{{\"code\":\"{code}\"}}")
        }));
        var error = await Assert.ThrowsAsync<NoteAskException>(() => client.Reader.Authorize("user", Guid.NewGuid(), default));
        Assert.Equal(expected, error.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Zażółć 😀 \n\t \"quote\" \\path")]
    public async Task StreamingEnvelopeReturnsExactUnicodeAndEscapes(string content)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { content }));
        Assert.Equal(content, await BoundedCoreContent.Read(stream, 128, default));
    }

    [Theory]
    [InlineData("""{"content":"x","content":"y"}""")]
    [InlineData("""{"content":"x","other":1}""")]
    [InlineData("""{"Content":"x"}""")]
    [InlineData("""{"content":"\uD800"}""")]
    [InlineData("""{"content":null}""")]
    [InlineData("""{"content":"x"} trailing""")]
    public async Task StreamingEnvelopeRejectsAmbiguousOrInvalidContent(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var error = await Assert.ThrowsAsync<NoteAskException>(() => BoundedCoreContent.Read(stream, 128, default));
        Assert.Equal(502, error.Status);
    }

    [Fact]
    public async Task DecodedCapAppliesBeforeConsumingTheWholeEscapedResponse()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"content\":\"" + string.Concat(Enumerable.Repeat("\\u0061", 10000)) + "\"}");
        using var stream = new MemoryStream(bytes);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => BoundedCoreContent.Read(stream, 32, default));
        Assert.Equal(413, error.Status);
        Assert.True(stream.Position < bytes.Length);
    }

    [Fact]
    public async Task AuthorizationBatchesRespectEntryAndSerializedByteLimits()
    {
        var bucket = Guid.NewGuid();
        var calls = 0;
        using var client = Create(async request =>
        {
            calls++;
            var bytes = await request.Content!.ReadAsByteArrayAsync();
            Assert.True(bytes.Length <= 8192);
            using var json = JsonDocument.Parse(bytes);
            var entries = json.RootElement.GetProperty("bids").EnumerateObject().ToArray();
            Assert.InRange(entries.Length, 1, 32);
            return Json(JsonSerializer.Serialize(entries.ToDictionary(entry => entry.Name, _ => true)));
        });
        var map = Enumerable.Range(0, 80).ToDictionary(_ => Guid.NewGuid(), _ => bucket);
        Assert.Equal(80, (await client.Reader.Access("user", map, true, default)).Count);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task CancelledStreamingReadReleasesReaderCapacity()
    {
        var options = Options.Create(new NoteAskOptions());
        using var capacity = new NoteAskCapacity(options);
        var tokens = new Mock<IServiceAccessTokenProvider>();
        tokens.Setup(value => value.Get("base", It.IsAny<CancellationToken>())).ReturnsAsync("service");
        using var http = new HttpClient(new CancellationHandler());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PikaCoreAPI"] = "https://core.test/Api/v1"
        }).Build();
        var client = new CoreNoteReadClient(http, tokens.Object, configuration, options, capacity);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.Content("user", Guid.NewGuid(), "protected", cancellation.Token));
        Assert.Equal(4, capacity.Readers.CurrentCount);
    }

    [Fact]
    public async Task FullContentLimitIsAcceptedWithoutTruncation()
    {
        var content = new string('a', 1024 * 1024);
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { content }));
        Assert.Equal(content, await BoundedCoreContent.Read(stream, 1024 * 1024, default));
    }

    private sealed class CancellationHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new(HttpStatusCode.OK);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static Fixture Create(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => new(send);
    private sealed class Fixture : IDisposable
    {
        private readonly HttpClient _http;
        private readonly NoteAskCapacity _capacity;
        public CoreNoteReadClient Reader { get; }
        public Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
        {
            _http = new(new Handler(send));
            var tokens = new Mock<IServiceAccessTokenProvider>();
            tokens.Setup(value => value.Get("base", It.IsAny<CancellationToken>())).ReturnsAsync("service");
            var options = Options.Create(new NoteAskOptions());
            _capacity = new(options);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PikaCoreAPI"] = "https://core.test/Api/v1"
            }).Build();
            Reader = new(_http, tokens.Object, configuration, options, _capacity);
        }
        public void Dispose() { _http.Dispose(); _capacity.Dispose(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }
}
