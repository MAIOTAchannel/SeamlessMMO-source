using GatewayServer;

namespace GatewayServerTests;

public sealed class GuildDefaultNameTests
{
    [Fact]
    public void Create_PreservesExistingShortUserIdName()
    {
        Assert.Equal("user-1 の団", GuildDefaultName.Create("user-1"));
    }

    [Fact]
    public void Create_TruncatesCanonicalAuthUserIdAndKeepsSuffix()
    {
        const string userId = "0123456789abcdef0123456789abcdef";

        string name = GuildDefaultName.Create(userId);

        Assert.Equal("0123456789abcdef01234 の団", name);
        Assert.Equal(GuildService.MaxNameLength, name.Length);
        Assert.EndsWith(" の団", name, StringComparison.Ordinal);
        Assert.Equal(name, GuildDefaultName.Create(userId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Create_IsNonEmptyForAnyCanonicalInput(string? userId)
    {
        string name = GuildDefaultName.Create(userId);

        Assert.NotEmpty(name);
        Assert.True(name.Length <= GuildService.MaxNameLength);
    }

    [Fact]
    public void Create_DoesNotSplitSurrogatePairAtTruncationBoundary()
    {
        string userId = new string('a', GuildService.MaxNameLength - 4) + "😀tail";

        string name = GuildDefaultName.Create(userId);

        Assert.DoesNotContain('\uD83D', name);
        Assert.EndsWith(" の団", name, StringComparison.Ordinal);
        Assert.True(name.Length <= GuildService.MaxNameLength);
    }
}
