using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LegacyProgress;

internal static class DeterministicAssetId
{
    internal static readonly Guid NamespaceId = Guid.Parse("4d742c24-3304-5f62-a64f-976e952b664f");

    internal static Guid Create(string locationDomain, string userId, long sourceRevision, int slot, string itemId, int occurrence)
    {
        using var name = new MemoryStream();
        WriteString(name, "legacy-progress-asset-v1");
        WriteString(name, locationDomain);
        WriteString(name, userId);
        WriteInt64(name, sourceRevision);
        WriteInt32(name, slot);
        WriteString(name, itemId);
        WriteInt32(name, occurrence);

        Span<byte> namespaceBytes = stackalloc byte[16];
        NamespaceId.TryWriteBytes(namespaceBytes, bigEndian: true, out _);
        byte[] input = new byte[namespaceBytes.Length + name.Length];
        namespaceBytes.CopyTo(input);
        name.Position = 0;
        _ = name.Read(input, namespaceBytes.Length, checked((int)name.Length));
        byte[] hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
