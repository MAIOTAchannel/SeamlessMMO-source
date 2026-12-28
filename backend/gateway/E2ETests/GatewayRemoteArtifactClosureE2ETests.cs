using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Seamless.E2ETests;

/// <summary>Inspects the actual remote executable metadata, rather than test-project references.</summary>
[Trait("Hosting", "ManagedArtifact")]
public sealed class GatewayRemoteArtifactClosureE2ETests
{
    private static readonly string[] ForbiddenAssemblies =
    {
        "Npgsql",
        "Microsoft.Data.Sqlite",
        "SQLitePCLRaw.core",
        "SQLitePCLRaw.bundle_e_sqlite3",
    };

    private static readonly string[] ForbiddenLegacyTypes =
    {
        "IPlayerProgressStore",
        "PlayerProgressCoordinator",
        "ProgressWriteQueue",
        "SqlitePlayerProgressStore",
        "PostgresPlayerProgressStore",
    };

    private static readonly string[] ForbiddenLegacyMethods =
    {
        "LoadGuildsAtStartup",
    };

    [Fact]
    public void ReleaseRemoteGateway_HasNoLegacyDatabaseAssemblyOrTypeReference()
    {
        string path = TestPaths.ResolveServerDll("GatewayRemoteServerPublishDll");
        Assert.True(File.Exists(path), path);
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();

        string[] assemblyReferences = metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .ToArray();
        foreach (string forbidden in ForbiddenAssemblies)
            Assert.DoesNotContain(forbidden, assemblyReferences, StringComparer.Ordinal);

        string[] typeReferences = metadata.TypeReferences
            .Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Name))
            .ToArray();
        foreach (string forbidden in ForbiddenLegacyTypes)
            Assert.DoesNotContain(forbidden, typeReferences, StringComparer.Ordinal);

        string[] typeDefinitions = metadata.TypeDefinitions
            .Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name))
            .ToArray();
        foreach (string forbidden in ForbiddenLegacyTypes)
            Assert.DoesNotContain(forbidden, typeDefinitions, StringComparer.Ordinal);

        string[] memberReferences = metadata.MemberReferences
            .Select(handle => metadata.GetString(metadata.GetMemberReference(handle).Name))
            .ToArray();
        foreach (string forbidden in ForbiddenLegacyMethods)
            Assert.DoesNotContain(forbidden, memberReferences, StringComparer.Ordinal);

        string[] methodDefinitions = metadata.MethodDefinitions
            .Select(handle => metadata.GetString(metadata.GetMethodDefinition(handle).Name))
            .ToArray();
        foreach (string forbidden in ForbiddenLegacyMethods)
            Assert.DoesNotContain(forbidden, methodDefinitions, StringComparer.Ordinal);

        string directory = Path.GetDirectoryName(path)!;
        foreach (string forbidden in ForbiddenAssemblies)
            Assert.DoesNotContain(Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly),
                file => Path.GetFileName(file).Contains(forbidden, StringComparison.OrdinalIgnoreCase));
    }
}
