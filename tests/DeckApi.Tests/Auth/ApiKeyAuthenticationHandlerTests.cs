using DeckApi.Auth;

namespace DeckApi.Tests.Auth;

public sealed class ApiKeyAuthenticationHandlerTests
{
    [Fact]
    public void Matches_rejects_null_empty_and_whitespace_configured_keys()
    {
        Assert.False(ApiKeyAuthenticationHandler.Matches("   ", "   "));
        Assert.False(ApiKeyAuthenticationHandler.Matches("key", ""));
        Assert.False(ApiKeyAuthenticationHandler.Matches("key", "   "));
        Assert.False(ApiKeyAuthenticationHandler.Matches("key", null));
        Assert.False(ApiKeyAuthenticationHandler.Matches("", "secret"));
        Assert.True(ApiKeyAuthenticationHandler.Matches("secret", "secret"));
    }
}
