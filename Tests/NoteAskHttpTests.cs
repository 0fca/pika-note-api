using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using Swashbuckle.AspNetCore.Swagger;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskHttpTests(UserTokenAuthenticationTests.Fixture identity)
    : IClassFixture<UserTokenAuthenticationTests.Fixture>
{
    [Fact]
    public async Task RealCookieAndBearerPipelineReturnsOnlyContractFieldsAndAuthorizedNoteSources()
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        var note = fixture.Add("Infrastructure", "<p>WireGuard configuration.</p>");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        foreach (var cookie in new[] { false, true })
        {
            using var request = Request(fixture, cookie);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "answer", "retrievalComplete", "sources", "status", "traceId" },
                json.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
            Assert.Equal("found", json.RootElement.GetProperty("status").GetString());
            var source = Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray());
            Assert.Equal(new[] { "noteId", "title" }, source.EnumerateObject().Select(property => property.Name).Order().ToArray());
            Assert.Equal(Guid.Parse(note.Note.Id.ToString()), source.GetProperty("noteId").GetGuid());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://attacker.test")]
    public async Task CookiePostRejectsMissingOrHostileOriginBeforeAnyRetrieval(string? origin)
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture, true);
        request.Headers.Remove("Origin");
        if (origin != null) request.Headers.Add("Origin", origin);
        using var response = await client.SendAsync(request);
        await AssertError(response, 403);
        Assert.Empty(fixture.Core.Invocations);
        Assert.Empty(fixture.Metadata.Invocations);
    }

    [Theory]
    [InlineData("""{"bucketId":"invalid","question":"WireGuard"}""")]
    [InlineData("""{"bucketId":"00000000-0000-0000-0000-000000000001","question":"*"}""")]
    [InlineData("""{"bucketId":"00000000-0000-0000-0000-000000000001","question":"WireGuard","model":"evil"}""")]
    [InlineData("""{"bucketId":"00000000-0000-0000-0000-000000000001","question":"WireGuard","question":"other"}""")]
    public async Task StrictBodyValidationRejectsAmbiguousOrCallerControlledFields(string body)
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        await AssertError(response, 400);
        Assert.Empty(fixture.Core.Invocations);
    }

    [Fact]
    public async Task StreamingBodyCapWorksWithoutContentLength()
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture);
        request.Content = new StringContent(new string(' ', 9000) + "{}", Encoding.UTF8, "application/json");
        request.Headers.TransferEncodingChunked = true;
        using var response = await client.SendAsync(request);
        await AssertError(response, 413);
        Assert.Empty(fixture.Core.Invocations);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("inactive", 401)]
    [InlineData("active", 403)]
    public async Task AuthenticationAndRoleShortCircuitsUseSafeAskErrors(string? token, int status)
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture);
        request.Headers.Authorization = token == null ? null : new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        await AssertError(response, status);
        Assert.Empty(fixture.Core.Invocations);
    }

    [Fact]
    public async Task CorsPreflightDoesNotIntrospectOrRetrieve()
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        var before = identity.Tokens.Count;
        using var request = new HttpRequestMessage(HttpMethod.Options, "/notes/ask");
        request.Headers.Add("Origin", "https://note.lukas-bownik.net");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(before, identity.Tokens.Count);
        Assert.Empty(fixture.Core.Invocations);
    }

    [Fact]
    public async Task DisabledFeatureDoesNotTouchIndexOrInference()
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        fixture.Options.Enabled = false;
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service));
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture);
        using var response = await client.SendAsync(request);
        await AssertError(response, 503);
        Assert.Empty(fixture.Core.Invocations);
        Assert.Empty(fixture.Index.Invocations);
    }

    [Fact]
    public async Task GeneratedSwaggerIncludesTheManualBodyAndSecurityContract()
    {
        await using var api = await identity.CreateApiAsync();
        var swagger = api.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("note-ask-v1");
        var operation = swagger.Paths["/notes/ask"].Operations[Microsoft.OpenApi.Models.OperationType.Post];
        Assert.NotNull(operation.RequestBody);
        Assert.Contains("application/json", operation.RequestBody.Content.Keys);
        Assert.Equal(2, operation.Security.Count);
        var response = swagger.Components.Schemas["NoteAskResponse"];
        Assert.Equal(600, response.Properties["answer"].MaxLength);
        Assert.Equal(4, response.Properties["sources"].MaxItems);
        Assert.Equal(3, response.Properties["status"].Enum.Count);
    }

    [Fact]
    public async Task DevelopmentErrorsRemainSafeJsonInsteadOfDeveloperHtml()
    {
        using var fixture = new NoteAskFixture(token: "administrator");
        fixture.Index.Setup(value => value.CheckSchema(Moq.It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("private-upstream-description"));
        await using var api = await identity.CreateApiAsync(configureServices: services => services.AddSingleton(fixture.Service),
            development: true);
        using var client = UserTokenAuthenticationTests.Fixture.CreateClient(api);
        using var request = Request(fixture);
        using var response = await client.SendAsync(request);
        await AssertError(response, 503);
        Assert.DoesNotContain("private-upstream-description", await response.Content.ReadAsStringAsync());
    }

    private static HttpRequestMessage Request(NoteAskFixture fixture, bool cookie = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/notes/ask")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { bucketId = fixture.Bucket, question = "WireGuard" }),
                Encoding.UTF8, "application/json")
        };
        if (cookie)
        {
            request.Headers.Add("Cookie", ".AspNet.Identity=administrator");
            request.Headers.Add("Origin", "https://note.lukas-bownik.net");
        }
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "administrator");
        return request;
    }

    private static async Task AssertError(HttpResponseMessage response, int expected)
    {
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "code", "message", "traceId" },
            json.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
    }
}
