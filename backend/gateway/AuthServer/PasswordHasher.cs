using System.Security.Cryptography;

namespace AuthServer;

/// <summary>
/// PBKDF2-SHA256 によるパスワードハッシュの生成と検証。
/// ソルトと反復回数はユーザーごとに保存し、将来の反復回数引き上げに耐える形式にする。
/// </summary>
internal static class PasswordHasher
{
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int Iterations = 100_000;

    /// <summary>
    /// 新しいランダムソルトでパスワードをハッシュ化します。
    /// </summary>
    /// <param name="password">平文パスワード。</param>
    /// <returns>保存用の（ソルト, ハッシュ, 反復回数）。</returns>
    public static (byte[] Salt, byte[] Hash, int Iterations) Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        AuthMetrics.Pbkdf2Duration.Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        return (salt, hash, Iterations);
    }

    /// <summary>
    /// 保存済みのソルト・反復回数で平文を導出し直し、固定時間比較で一致を判定します。
    /// </summary>
    /// <param name="password">検証する平文パスワード。</param>
    /// <param name="salt">保存済みソルト。</param>
    /// <param name="expectedHash">保存済みハッシュ。</param>
    /// <param name="iterations">保存済み反復回数。</param>
    /// <returns>一致する場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public static bool Verify(string password, byte[] salt, byte[] expectedHash, int iterations)
    {
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expectedHash.Length);
        AuthMetrics.Pbkdf2Duration.Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        return CryptographicOperations.FixedTimeEquals(actual, expectedHash);
    }
}
