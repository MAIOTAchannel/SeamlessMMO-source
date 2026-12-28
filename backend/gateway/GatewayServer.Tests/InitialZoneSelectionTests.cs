using GatewayServer;

public class InitialZoneSelectionTests
{
    [Fact]
    public void DefaultZone_UnsetPreservesLegacyDeployment()
        => Assert.Equal("Zone_Default", InitialZoneSelection.ReadDefaultZoneName(_ => null));

    [Fact]
    public void DefaultZone_ConfiguredNameHandlesLegacyClientWithoutChangingExplicitSelection()
    {
        string name = InitialZoneSelection.ReadDefaultZoneName(key =>
            key == "GATEWAY_DEFAULT_INITIAL_ZONE_NAME" ? "StarterTown" : null);
        Assert.Equal("StarterTown", InitialZoneSelection.ResolvePreferredZoneName("", 1, 1, name));
        Assert.Equal("StarterTownEast", InitialZoneSelection.ResolvePreferredZoneName("StarterTownEast", 1, 1, name));
        Assert.True(InitialZoneSelection.ShouldUseConnectedZoneId("", 23, 1));
        Assert.Null(InitialZoneSelection.ResolvePreferredZoneName("", 23, 1, name));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" StarterTown")]
    [InlineData("StarterTown ")]
    [InlineData("Starter\nTown")]
    public void DefaultZone_RejectsInvalidConfiguration(string value)
    {
        var error = Assert.Throws<InitialZoneConfigurationException>(() => InitialZoneSelection.ReadDefaultZoneName(_ => value));
        Assert.Contains("GATEWAY_DEFAULT_INITIAL_ZONE_NAME", error.Message);
    }

    [Fact]
    public void DefaultZone_EnforcesNameLength()
    {
        Assert.Equal(new string('z', 128), InitialZoneSelection.ReadDefaultZoneName(_ => new string('z', 128)));
        Assert.Throws<InitialZoneConfigurationException>(() => InitialZoneSelection.ReadDefaultZoneName(_ => new string('z', 129)));
    }

    [Fact]
    public void ShouldUseConnectedZoneId_ExplicitNameTakesPriority()
    {
        bool actual = InitialZoneSelection.ShouldUseConnectedZoneId(
            "HauntedVillage",
            requestedZoneId: 2,
            legacyInitialZoneId: 1);

        Assert.False(actual);
    }

    [Fact]
    public void ShouldUseConnectedZoneId_AllowsNonLegacyIdWithoutName()
    {
        bool actual = InitialZoneSelection.ShouldUseConnectedZoneId(
            requestedZoneName: string.Empty,
            requestedZoneId: 2,
            legacyInitialZoneId: 1);

        Assert.True(actual);
    }

    [Fact]
    public void ResolvePreferredZoneName_PrefersExplicitName()
    {
        string? actual = InitialZoneSelection.ResolvePreferredZoneName(
            " HauntedVillage ",
            requestedZoneId: 1,
            legacyInitialZoneId: 1,
            legacyInitialZoneName: "Zone_Default");

        Assert.Equal("HauntedVillage", actual);
    }

    [Fact]
    public void ResolvePreferredZoneName_PreservesLegacyDefaultRequest()
    {
        string? actual = InitialZoneSelection.ResolvePreferredZoneName(
            requestedZoneName: string.Empty,
            requestedZoneId: 1,
            legacyInitialZoneId: 1,
            legacyInitialZoneName: "Zone_Default");

        Assert.Equal("Zone_Default", actual);
    }

    [Fact]
    public void ResolvePreferredZoneName_LeavesNonLegacyIdUnconstrained()
    {
        string? actual = InitialZoneSelection.ResolvePreferredZoneName(
            requestedZoneName: null,
            requestedZoneId: 2,
            legacyInitialZoneId: 1,
            legacyInitialZoneName: "Zone_Default");

        Assert.Null(actual);
    }
}
