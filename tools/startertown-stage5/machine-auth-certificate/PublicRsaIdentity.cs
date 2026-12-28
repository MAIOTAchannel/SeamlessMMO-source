// Public material only. Compatible with Windows PowerShell 5.1/.NET Framework.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
namespace Stage5MachineCertificate
{
    public static class PublicRsaIdentity
    {
        static byte[] Der(byte tag, byte[] value)
        {
            var bytes = new List<byte>(); bytes.Add(tag);
            if (value.Length < 128) bytes.Add((byte)value.Length);
            else
            {
                var length = new List<byte>(); int n = value.Length;
                while (n > 0) { length.Insert(0, (byte)n); n >>= 8; }
                bytes.Add((byte)(128 + length.Count)); bytes.AddRange(length);
            }
            bytes.AddRange(value); return bytes.ToArray();
        }
        static byte[] Join(params byte[][] parts)
        {
            var result = new List<byte>(); foreach (var part in parts) result.AddRange(part);
            return result.ToArray();
        }
        static byte[] Integer(byte[] value)
        {
            if (value == null || value.Length == 0) throw new ArgumentException("Missing public RSA integer.");
            int first = 0; while (first < value.Length - 1 && value[first] == 0) first++;
            var result = new List<byte>(); if ((value[first] & 128) != 0) result.Add(0);
            for (int i = first; i < value.Length; i++) result.Add(value[i]);
            return Der(2, result.ToArray());
        }
        public static string SpkiSha256(RSA rsa)
        {
            return SpkiSha256(rsa.ExportParameters(false));
        }
        public static string SpkiSha256(RSAParameters p)
        {
            byte[] algorithm = { 0x30,0x0d,0x06,0x09,0x2a,0x86,0x48,0x86,0xf7,0x0d,0x01,0x01,0x01,0x05,0x00 };
            var key = Der(0x30, Join(Integer(p.Modulus), Integer(p.Exponent)));
            var spki = Der(0x30, Join(algorithm, Der(3, Join(new byte[] { 0 }, key))));
            return Sha256(spki);
        }
        public static string Sha256(byte[] bytes)
        {
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
        }
    }
}
