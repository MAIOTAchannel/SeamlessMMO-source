using System;
using System.IO;
using System.Security.Cryptography;

namespace Seamless.WorldStreaming
{
    /// <summary>元シーンファイルの内容ハッシュ。分割ツールと Editor 側の古さ判定で同じ値を使う。</summary>
    public static class WorldStreamingHash
    {
        public static string ComputeFile(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
