using PikaNoteAPI.Domain.ConfirmedActions;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class ConfirmedNotePayloadTests
{
    [Fact]
    public void PlainTextIsEscaped()
    {
        Assert.True(ConfirmedNotePayload.TryRender("A note", "<script>&", out var html));
        Assert.Equal("<pre>&lt;script&gt;&amp;</pre>", html);
    }

    [Theory]
    [InlineData("../bad", "text")]
    [InlineData(" title", "text")]
    [InlineData("title", "")]
    [InlineData("title", "\0")]
    public void InvalidPayloadIsRejected(string title, string body) =>
        Assert.False(ConfirmedNotePayload.TryRender(title, body, out _));
}
