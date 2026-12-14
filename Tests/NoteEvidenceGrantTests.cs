using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class NoteEvidenceGrantTests
{
    private static NoteAskOptions Settings() => new()
    {
        DelegationEnabled = true, DelegationKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    };

    [Fact]
    public void GrantBindsBucketQuestionAndProviderKey()
    {
        var settings = Settings();
        using var issuer = new NoteEvidenceGrantCodec(Options.Create(settings));
        using var replica = new NoteEvidenceGrantCodec(Options.Create(settings));
        using var foreign = new NoteEvidenceGrantCodec(Options.Create(Settings()));
        var bucket = Guid.NewGuid();
        var token = issuer.Issue("verified-user-token", bucket, "WireGuard");
        Assert.DoesNotContain("verified-user-token", token);
        var grant = Assert.IsType<NoteEvidenceGrant>(replica.Open(token));
        Assert.True(grant.Matches(bucket, "WireGuard"));
        Assert.False(grant.Matches(Guid.NewGuid(), "WireGuard"));
        Assert.False(grant.Matches(bucket, "Other question"));
        Assert.Null(foreign.Open(token));
        Assert.Null(replica.Open(token[..20] + (token[20] == 'A' ? "B" : "A") + token[21..]));
    }

    [Fact]
    public void ExpiredOrDisabledGrantCannotBeRedeemed()
    {
        var settings = Settings();
        settings.DelegationLifetimeSeconds = -1;
        using var issuer = new NoteEvidenceGrantCodec(Options.Create(settings));
        Assert.Null(issuer.Open(issuer.Issue("verified-user-token", Guid.NewGuid(), "Question")));
        using var disabled = new NoteEvidenceGrantCodec(Options.Create(new NoteAskOptions()));
        Assert.Null(disabled.Open("ng1.invalid"));
    }
}
