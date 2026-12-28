using AuthServer;
using Xunit;

public sealed class AuthLoopbackOptionsTests
{
    private static AuthServerOptions Options(params (string Key, string? Value)[] values)
    {
        var env = values.ToDictionary(x => x.Key, x => x.Value);
        return AuthServerOptions.FromEnvironment(name => env.GetValueOrDefault(name));
    }

    [Fact]
    public void DefaultBindingRemainsAnyAndExplicitLoopbackIsAccepted()
    {
        Assert.False(Options(("AUTH_ENVIRONMENT", "Development")).BindLoopbackOnly);
        Assert.True(Options(("AUTH_ENVIRONMENT", "Development"), ("AUTH_BIND_LOOPBACK_ONLY", "true")).BindLoopbackOnly);
        Assert.False(Options(("AUTH_ENVIRONMENT", "Development"), ("AUTH_BIND_LOOPBACK_ONLY", "false")).BindLoopbackOnly);
    }

    [Theory]
    [InlineData("")]
    [InlineData("maybe")]
    [InlineData("2")]
    public void InvalidBindingValueIsRejected(string value)
    {
        Assert.Throws<AuthServerConfigurationException>(() => Options(("AUTH_ENVIRONMENT", "Development"), ("AUTH_BIND_LOOPBACK_ONLY", value)));
    }

    [Fact]
    public void ProductionLoopbackStillRequiresTls()
    {
        Assert.Throws<AuthServerConfigurationException>(() => Options(("AUTH_ENVIRONMENT", "Production"), ("AUTH_TOKEN_SECRET", "synthetic-strong-token"), ("AUTH_BIND_LOOPBACK_ONLY", "true")));
    }
}
