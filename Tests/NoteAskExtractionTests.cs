using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskExtractionTests
{
    private readonly NoteAskExtractor extractor = new();

    [Fact]
    public void SharedEvidenceRankingPrefersExactIdentifiersAndLocalFields()
    {
        Assert.True(NoteAskTerms.EvidenceMatchRank("What is the login?", "Access", "login: test333") >
            NoteAskTerms.EvidenceMatchRank("What is the login?", "Access", "The login was discussed."));
        Assert.Equal(0, NoteAskTerms.EvidenceMatchRank("test333", "Access", "test3334"));
        Assert.True(NoteAskTerms.EvidenceMatchRank("WireGuard IPv6", "Network", "WireGuard IPv6") >
            NoteAskTerms.EvidenceMatchRank("WireGuard IPv6", "Network", "WireGuard\nIPv6"));
        Assert.Equal(0, NoteAskTerms.EvidenceMatchRank("3", "Access", "13"));
    }

    [Fact]
    public void MaskedHtmlSubtreesAreRemovedButOtherEvidenceRemains()
    {
        var content = "<p>WireGuard uses UDP 51820.</p><div data-pika-mask='1'>DO_NOT_INDEX_SECRET<input type='password' value='SECOND_SECRET'></div><p>Backups last 14 days.</p>";
        var result = extractor.Extract(content, "note");
        Assert.True(result.Complete);
        var evidence = string.Join("\n", result.Chunks);
        Assert.Contains("WireGuard", evidence);
        Assert.Contains("Backups", evidence);
        Assert.DoesNotContain("DO_NOT_INDEX_SECRET", evidence);
        Assert.DoesNotContain("SECOND_SECRET", evidence);
    }

    [Fact]
    public void MaskedSheetCellsAreRedactedWithoutRemovingOtherRows()
    {
        var content = JsonSerializer.Serialize(new
        {
            columns = new[] { new { field = "name", label = "Name" }, new { field = "credential", label = "Credential" } },
            rows = new[] { new { name = "WireGuard", credential = "DO_NOT_INDEX_SECRET" },
                           new { name = "PostgreSQL", credential = "Visible value" } },
            presentation = new
            {
                version = 1,
                rowIds = new[] { "row-first", "row-second" },
                maskedCells = new Dictionary<string, string[]> { ["row-first"] = ["credential"] }
            }
        });
        var result = extractor.Extract(content, "sheet");
        Assert.True(result.Complete);
        var evidence = string.Join("\n", result.Chunks);
        Assert.Contains("WireGuard", evidence);
        Assert.Contains("Visible value", evidence);
        Assert.DoesNotContain("DO_NOT_INDEX_SECRET", evidence);
    }

    [Theory]
    [InlineData("{\"columns\":[{\"field\":\"a\",\"label\":\"A\"}],\"rows\":[{\"a\":\"SECRET\"}],\"presentation\":{\"version\":2,\"rowIds\":[\"row-a\"],\"maskedCells\":{\"row-a\":[\"a\"]}}}")]
    [InlineData("{\"columns\":[{\"field\":\"a\",\"label\":\"A\"}],\"rows\":[{\"a\":\"SECRET\"}],\"presentation\":{\"version\":1,\"rowIds\":[],\"maskedCells\":{\"row-a\":[\"a\"]}}}")]
    public void MalformedSheetMaskPolicyExcludesWholeDocument(string content)
    {
        var result = extractor.Extract(content, "sheet");
        Assert.False(result.Complete);
        Assert.Empty(result.Chunks);
    }

    [Fact]
    public void MaskedSheetCannotCopySecretThroughLegacyColumnLabelFallback()
    {
        var content = """
            {"columns":[{"field":"secret","label":"Secret"},{"field":"visible","label":"secret"}],
             "rows":[{"secret":"DO_NOT_INDEX_SECRET"}],
             "presentation":{"version":1,"rowIds":["row-a"],"maskedCells":{"row-a":["secret"]}}}
            """;
        var result = extractor.Extract(content, "sheet");
        Assert.False(result.Complete);
        Assert.Empty(result.Chunks);
    }

    [Fact]
    public void MaskedSheetCellInPlainCsvFailsClosed()
    {
        var result = extractor.Extract("Name,Value\\nVisible,<input type=password value=secret>", "sheet");
        Assert.False(result.Complete);
    }

    [Fact]
    public void HtmlPreservesCodeListsTableAndOriginalUnicodeWithoutResourcesOrHiddenValues()
    {
        var content = JsonSerializer.Serialize(new { content = """
            <h1>Zażółć é 😀</h1><p>Wire<strong>Guard</strong> &amp; IPv6</p>
            <pre><code>if (ready) {
              return ".NET C++";
            }</code></pre><ul><li>First</li><li>Second</li></ul>
            <table><tr><th>Name</th><th>Value</th></tr><tr><td>IPv6</td><td>::1</td></tr></table>
            <input hidden value="PRIVATE"><input type=text value="ALSO_PRIVATE">
            <script>fetch("https://invalid.test/SECRET")</script><style>CSS_SECRET</style>
            <img src="file:///RESOURCE_SECRET"><div data-pika-runtime>RUNTIME_SECRET</div>
            <div hidden>HIDDEN_SECRET</div>
            """ });
        var result = extractor.Extract(content, "note");
        Assert.True(result.Complete);
        var text = Assert.Single(result.Chunks);
        Assert.Contains("Zażółć é 😀", text);
        Assert.Contains("WireGuard & IPv6", text);
        Assert.Contains("if (ready) {\n  return \".NET C++\";\n}", text);
        Assert.Contains("• First\n• Second", text);
        Assert.Contains("Name\tValue", text);
        Assert.Contains("IPv6\t::1", text);
        Assert.DoesNotContain("PRIVATE", text);
        Assert.DoesNotContain("SECRET", text);
    }

    [Theory]
    [InlineData("{\"columns\":[{\"field\":\"name\",\"label\":\"Name\"},{\"field\":\"value\",\"label\":\"Value\"}],\"rows\":[{\"name\":\"WireGuard\",\"value\":\"=SUM(1,2)\"}]}", "Name\tValue\nWireGuard\t=SUM(1,2)")]
    [InlineData("[[\"Name\",\"Value\"],[\"WireGuard\",\"IPv6\"]]", "Name\tValue\nWireGuard\tIPv6")]
    [InlineData("[{\"Name\":\"WireGuard\",\"Value\":\"IPv6\"}]", "Name\tValue\nWireGuard\tIPv6")]
    [InlineData("{\"csv\":\"Name;Value\\nWireGuard;\\\"IPv6; literal\\\"\"}", "Name\tValue\nWireGuard\tIPv6; literal")]
    [InlineData("{\"content\":\"Name,Value\\nWireGuard,IPv6\"}", "Name\tValue\nWireGuard\tIPv6")]
    public void EditorSheetFormatsAreExtractedAsLiteralRows(string content, string expected)
    {
        var result = extractor.Extract(content, "sheet");
        Assert.True(result.Complete);
        Assert.Equal(expected, Assert.Single(result.Chunks));
    }

    [Fact]
    public void NestedJsonStringsAreSupportedWithoutNormalizingEvidence()
    {
        var payload = "[[\"Name\"],[\"Zażółć é\"]]";
        var content = JsonSerializer.Serialize(new { content = JsonSerializer.Serialize(payload) });
        var result = extractor.Extract(content, "sheet");
        Assert.True(result.Complete);
        Assert.Equal("Name\nZażółć é", Assert.Single(result.Chunks));
    }

    [Fact]
    public void ChunkBoundariesPreserveGraphemesOverlapAndAllOriginalCode()
    {
        var text = string.Concat(Enumerable.Range(0, 120).Select(i => $"{i}: Zażółć é 😀 WireGuard IPv6 .NET C++\n"));
        var result = extractor.Extract("<pre>" + text + "</pre>", "note");
        Assert.True(result.Complete);
        Assert.True(result.Chunks.Count > 2);
        var original = text.Trim();
        var boundaries = StringInfo.ParseCombiningCharacters(original).ToHashSet();
        boundaries.Add(original.Length);
        var offset = 0;
        for (var i = 0; i < result.Chunks.Count; i++)
        {
            var chunk = result.Chunks[i];
            Assert.InRange(chunk.Length, 1, 1000);
            Assert.Contains(offset, boundaries);
            Assert.Contains(offset + chunk.Length, boundaries);
            Assert.Equal(chunk, original.Substring(offset, chunk.Length));
            if (i == result.Chunks.Count - 1) Assert.Equal(original.Length, offset + chunk.Length);
            else
            {
                var end = offset + chunk.Length;
                var next = original.IndexOf(result.Chunks[i + 1], end - 220, StringComparison.Ordinal);
                Assert.InRange(end - next, 175, 220);
                Assert.True(char.IsWhiteSpace(original[next - 1]));
                offset = next;
            }
        }
    }

    [Fact]
    public void LongGraphemeDoesNotLoopOrSplitAndPathologicalGraphemeIsExcluded()
    {
        var grapheme = "e" + new string('\u0301', 1099);
        var result = extractor.Extract("<pre>" + grapheme + " remainder</pre>", "note");
        Assert.True(result.Complete);
        Assert.Equal(grapheme, result.Chunks[0]);
        var pathological = extractor.Extract("<pre>e" + new string('\u0301', 1201) + "</pre>", "note");
        Assert.False(pathological.Complete);
        Assert.Empty(pathological.Chunks);
    }

    [Fact]
    public void ByteLimitUsesUtf8AndIsNeverRaisedAboveOneMiB()
    {
        var bounded = new NoteAskExtractor(20);
        Assert.True(bounded.Extract(new string('ą', 10), "note").Complete);
        var result = bounded.Extract(new string('ą', 11), "note");
        Assert.False(result.Complete);
        Assert.Equal("content_limit", result.Reason);
        Assert.Empty(result.Chunks);
        Assert.Throws<ArgumentOutOfRangeException>(() => new NoteAskExtractor(1024 * 1024 + 1));
        Assert.False(extractor.Extract(new string('a', 1024 * 1024 + 1), "note").Complete);
    }

    [Fact]
    public void DependencyInjectionUsesConfiguredByteBudget()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<NoteAskOptions>>(Options.Create(new NoteAskOptions { MaximumContentBytes = 20 }));
        services.AddSingleton<INoteAskExtractor, NoteAskExtractor>();
        using var provider = services.BuildServiceProvider();
        var result = provider.GetRequiredService<INoteAskExtractor>().Extract(new string('ą', 11), "note");
        Assert.False(result.Complete);
        Assert.Equal("content_limit", result.Reason);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("attachment")]
    [InlineData("pdf")]
    [InlineData("unknown")]
    public void UnsupportedTypesNeverReturnEvidence(string type)
    {
        var result = extractor.Extract("<p>WireGuard</p>", type);
        Assert.False(result.Complete);
        Assert.Equal("unsupported", result.Reason);
        Assert.Empty(result.Chunks);
    }

    [Fact]
    public void MalformedAndOverLimitStructuresFailClosed()
    {
        string[] invalidHtml =
        [
            "{\"content\":",
            string.Concat(Enumerable.Repeat("<div>", 65)) + "text",
            string.Concat(Enumerable.Repeat("<br>", 100_001)),
            "<p>\ud800</p>"
        ];
        foreach (var content in invalidHtml)
        {
            var result = extractor.Extract(content, "note");
            Assert.False(result.Complete);
            Assert.Empty(result.Chunks);
        }
        string[] invalidSheets =
        [
            "Name,Value\n\"Unclosed",
            "{\"unsupported\":true}",
            JsonSerializer.Serialize(Enumerable.Range(0, 2002).Select(i => new[] { i.ToString() })),
            JsonSerializer.Serialize(new[] { Enumerable.Repeat("", 201).ToArray() }),
            JsonSerializer.Serialize(Enumerable.Range(0, 201).Select(_ => Enumerable.Repeat("x", 100).ToArray()))
        ];
        foreach (var content in invalidSheets)
        {
            var result = extractor.Extract(content, "sheet");
            Assert.False(result.Complete);
            Assert.Empty(result.Chunks);
        }
    }

    [Fact]
    public void LexicalTermsNormalizeOnlyKeysAndKeepTechnicalIdentifiers()
    {
        var terms = NoteAskTerms.Extract("Please find my notes about WireGuard IPv6 .NET C++ wg-tunnel 2001:db8::1 e\u0301 WireGuard");
        Assert.Equal(new[] { "wireguard", "ipv6", ".net", "c++", "wg-tunnel", "2001:db8::1", "é" }, terms);
        Assert.Equal(new[] { "wireguard", "ipv6" }, NoteAskTerms.Extract("Proszę pokaż informacje o konfiguracji WireGuard i IPv6")
            .Where(term => term != "konfiguracji"));
    }

    [Theory]
    [InlineData("Please find WireGuard IPv6 configuration", "WireGuard IPv6 configuration on the tunnel.", true)]
    [InlineData("Where are .NET notes?", "This uses .NET 10.", true)]
    [InlineData("Find C++", "C is unrelated to C++.", true)]
    [InlineData("Find wg-tunnel", "wg-tunnel is the saved interface.", true)]
    [InlineData("Find WireGuard IPv6", "WireGuard setup for IPv4.", false)]
    [InlineData("Find WireGuard", "WireGuardish is another word.", false)]
    [InlineData("Find server configuration", "Server configuration example.", false)]
    [InlineData("Find holiday", "A holiday was mentioned.", false)]
    [InlineData("Find WireGuard IPv6", "IPv6 configuration only; a wireguardish label.", false)]
    [InlineData("Find WireGuard configuration", "WireGuard is the topic of this introduction.", false)]
    [InlineData("Find 1", "There is 1 setting.", false)]
    public void StrongMatchingRequiresSpecificWholeTokensRatherThanGenericOverlap(string question, string evidence, bool expected) =>
        Assert.Equal(expected, NoteAskTerms.IsStrongMatch(question, evidence));

    [Theory]
    [InlineData("Database recovery", "Database recovery", 2)]
    [InlineData("database", "Database recovery", 1)]
    [InlineData("Recovery", "Database recovery", 1)]
    [InlineData("Database", "Databases", 0)]
    [InlineData("Database backup", "Database recovery backup", 0)]
    [InlineData("Zażółć", "Zażółć gęślą", 1)]
    [InlineData("C++", "C++ notes", 1)]
    [InlineData("C", "C++ notes", 0)]
    [InlineData("How is database recovery performed?", "Database recovery", 0)]
    [InlineData("Summarize database recovery", "Database recovery", 0)]
    [InlineData("Find how backups work", "How backups work", 0)]
    [InlineData("Czy mam notatkę o Database?", "Database recovery", 1)]
    public void TitleDiscoveryUsesWholeTokensAndDoesNotAnswerAnalyticalQuestions(string question, string title, int rank) =>
        Assert.Equal(rank, NoteAskTerms.TitleMatchRank(question, title));

    [Fact]
    public void DistantUnrelatedTokensAreNotStrongMultiTermEvidence() =>
        Assert.False(NoteAskTerms.IsStrongMatch("Find WireGuard IPv6", "WireGuard introduction. " + new string('x', 400) + " IPv6 appendix."));

    [Fact]
    public void TopicTitleMustNotBePassedAsBodyProof()
    {
        const string question = "Find WireGuard IPv6";
        const string title = "WireGuard IPv6";
        const string unrelatedBody = "Holiday packing checklist and restaurant reservations.";
        Assert.False(NoteAskTerms.IsStrongMatch(question, unrelatedBody));
        // Concatenated title/body is indistinguishable from a heading in real evidence.
        Assert.True(NoteAskTerms.IsStrongMatch(question, title + "\n" + unrelatedBody));
    }
}
