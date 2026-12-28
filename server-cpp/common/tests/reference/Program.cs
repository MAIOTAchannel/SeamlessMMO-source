using Backend.Shared;
using Seamless.Shared;
using System.Security.Cryptography;

var now = DateTimeOffset.FromUnixTimeSeconds(1700000000).AddTicks(1234567);
var guid = Guid.Parse("01234567-89ab-4def-8123-456789abcdef");
const string secret = "例-test-key";
const string user = "user";
const string name = "雪😀";
var lifetime = TimeSpan.FromSeconds(60);
Console.WriteLine(AuthTokenCodec.Issue(user, now, lifetime, secret));
Console.WriteLine(AuthTokenCodec.Issue(user, name, now, lifetime, secret));
Console.WriteLine(AuthTokenCodec.IssueV3(user, name, guid, now, lifetime, secret));
var salt = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
var hash = Rfc2898DeriveBytes.Pbkdf2("雪", salt, 100000, HashAlgorithmName.SHA256, 32);
if (!AuthServer.PasswordHasher.Verify("雪", salt, hash, 100000)) throw new Exception("PasswordHasher rejected the vector");
Console.WriteLine(Convert.ToBase64String(hash));
Console.WriteLine(StructuredEventLog.FormatEvent("full", "雪😀\r\n\t<>&+`\"'", "srv\u0085x",
    "login", "ok", playerId: "u", zoneId: "　", eventId: guid, timestampUtc: now,
    writeExtraFields: writer =>
    {
        StructuredEventLog.WriteSafeString(writer, "reason", "ok\n!");
        StructuredEventLog.WriteSafeNumber(writer, "elapsed", 1e-6);
        StructuredEventLog.WriteSafeBoolean(writer, "cached", false);
        StructuredEventLog.WriteSafeNumber(writer, "whole", 1e16);
        StructuredEventLog.WriteSafeNumber(writer, "boundary", 1e17);
    }));

// Only the timing sink is stubbed. The linked PasswordHasher runs the real verification.
namespace AuthServer
{
    internal static class AuthMetrics
    {
        public static readonly Timing Pbkdf2Duration = new();
        public static double ElapsedSeconds(long start) => 0;
        internal sealed class Timing { public void Observe(double elapsed) { } }
    }
}
