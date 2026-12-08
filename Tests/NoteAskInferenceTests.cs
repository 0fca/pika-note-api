using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Moq;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskInferenceTests
{
    [Theory]
    [InlineData("""{"status":"not_found","answer":"No.","sourceIds":[]}""")]
    [InlineData("""{"status":"found","answer":"Yes.","sourceIds":["unknown"]}""")]
    [InlineData("""{"status":"found","answer":"Yes.","sourceIds":["S1","S1"]}""")]
    [InlineData("""{"status":"found","answer":"Yes.","sourceIds":[]}""")]
    [InlineData("""{"status":"found","answer":"One. Two. Three. Four.","sourceIds":["S1"]}""")]
    [InlineData("""{"status":"found","answer":"Yes.","sourceIds":["S1"],"tool":"unsafe"}""")]
    public async Task InvalidStatusesAnswersAndCitationsAreSafeUpstreamErrors(string json)
    {
        using var fixture = new Fixture(json);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Client.Answer("network",
            [new("S1", "Architecture", "Network layer.")], default));
        Assert.Equal(502, error.Status);
    }

    [Fact]
    public async Task FixedProfileUsesOnlyDedicatedServiceIdentityWithoutBrowserCredentials()
    {
        using var fixture = new Fixture("""{"status":"found","answer":"Network layers are documented.","sourceIds":["S1"]}""");
        var result = await fixture.Client.Answer("network", [new("S1", "Architecture", "Network layer.")], default);
        Assert.Equal("found", result.Status);
        Assert.Equal("https://chat.test/v1/Inference/GroundedAnswer", fixture.RequestUri);
        Assert.Equal("dedicated", fixture.Authorization);
        Assert.False(fixture.Cookie);
        using var body = System.Text.Json.JsonDocument.Parse(fixture.Body!);
        Assert.Equal("note-ask", body.RootElement.GetProperty("profile").GetString());
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());
        Assert.DoesNotContain("userToken", fixture.Body);
        Assert.DoesNotContain("model", fixture.Body);
    }

    [Fact]
    public async Task EvidenceBudgetRejectsBeforeSendingOrAuthenticating()
    {
        using var fixture = new Fixture("{}");
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Client.Answer("network",
            [new("S1", "Architecture", new string('ż', 1000))], default));
        Assert.Equal(503, error.Status);
        Assert.Null(fixture.RequestUri);
        Assert.Empty(fixture.Tokens.Invocations);
    }

    [Theory]
    [InlineData("ASCII")]
    [InlineData("Zażółć gęślą jaźń")]
    [InlineData("Quote \" and backslash \\")]
    [InlineData("😀")]
    public void SerializedBudgetIncludesAllWireOverhead(string text)
    {
        NoteAskEvidence[] evidence = [new("S1", "Title", text), new("S2", "Second", text)];
        var exact = NoteAskEvidenceBudget.SerializedBytes(evidence);
        var selected = NoteAskEvidenceBudget.Select(evidence, exact, _ => true);
        Assert.Equal(evidence, selected.ToArray());
        var clipped = NoteAskEvidenceBudget.Select(evidence, exact - 1, _ => true);
        Assert.True(NoteAskEvidenceBudget.SerializedBytes(clipped) <= exact - 1);
        using var json = System.Text.Json.JsonDocument.Parse(NoteAskEvidenceBudget.SerializeRequest("q", selected));
        Assert.Equal(exact, Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("evidence").GetRawText()));
    }

    [Fact]
    public void ClippingPreservesRelevantSuffixAndScalarBoundaries()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 200)) + " WireGuard";
        var selected = NoteAskEvidenceBudget.Select([new("S1", "Title", text)], 150,
            item => item.Text.Contains("WireGuard"));
        Assert.Single(selected);
        Assert.EndsWith("WireGuard", selected[0].Text);
        Assert.True(NoteAskEvidenceBudget.SerializedBytes(selected) <= 150);
        Assert.DoesNotContain("\uFFFD", selected[0].Text);
    }

    [Fact]
    public async Task InferenceDeadlineCancelsTransportAndReleasesCapacity()
    {
        var options = Options.Create(new NoteAskOptions { ChatBaseUrl = "https://chat.test", InferenceSeconds = 1 });
        using var capacity = new NoteAskCapacity(options);
        var tokens = new Mock<IServiceAccessTokenProvider>();
        tokens.Setup(value => value.Get("note-ask-inference", It.IsAny<CancellationToken>())).ReturnsAsync("service");
        using var http = new HttpClient(new CancellationHandler());
        var client = new GroundedAnswerClient(http, tokens.Object, options, capacity);
        var error = await Assert.ThrowsAsync<NoteAskException>(() =>
            client.Answer("network", [new("S1", "Architecture", "Network layer.")], default));
        Assert.Equal(504, error.Status);
        Assert.Equal(2, capacity.Inference.CurrentCount);
    }

    private sealed class CancellationHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new(HttpStatusCode.OK);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public Mock<IServiceAccessTokenProvider> Tokens { get; } = new(MockBehavior.Strict);
        private readonly HttpClient _http;
        private readonly NoteAskCapacity _capacity;
        public GroundedAnswerClient Client { get; }
        public string? RequestUri;
        public string? Authorization;
        public string? Body;
        public bool Cookie;
        public Fixture(string response)
        {
            var options = Options.Create(new NoteAskOptions { ChatBaseUrl = "https://chat.test/" });
            _capacity = new(options);
            Tokens.Setup(value => value.Get("note-ask-inference", It.IsAny<CancellationToken>())).ReturnsAsync("dedicated");
            _http = new(new Handler(async request =>
            {
                RequestUri = request.RequestUri!.ToString();
                Authorization = request.Headers.Authorization?.Parameter;
                Cookie = request.Headers.Contains("Cookie");
                Body = await request.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
            }));
            Client = new(_http, Tokens.Object, options, _capacity);
        }
        public void Dispose() { _http.Dispose(); _capacity.Dispose(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }
}
