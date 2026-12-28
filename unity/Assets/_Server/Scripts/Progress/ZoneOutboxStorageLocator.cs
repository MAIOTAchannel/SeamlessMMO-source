using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.ZoneProgress
{
    /// <summary>Resolves the one explicitly configured shared durable-outbox directory.</summary>
    public sealed class ZoneOutboxStorageLocator
    {
        public const string StorageRootEnvironmentVariable = "ZONE_OUTBOX_STORAGE_ROOT";
        private readonly string _root;

        public ZoneOutboxStorageLocator(string storageRoot = null)
        {
            _root = ValidateRoot(storageRoot ?? Environment.GetEnvironmentVariable(StorageRootEnvironmentVariable));
        }

        public string StorageRoot { get { return _root; } }

        /// <summary>Runs the deployment compatibility check before accepting gameplay.</summary>
        public void Probe()
        {
            string probe = Path.Combine(_root, ".zone-outbox-probe-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(probe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough))
                {
                    stream.WriteByte(0);
                    stream.Flush(true);
                    if (!stream.CanWrite) throw new IOException("Durable outbox storage is not writable.");
                }
            }
            finally
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
        }

        /// <summary>Only a SHA-256 digest is exposed in the file name; identity remains authoritative in the journal header.</summary>
        public string GetPath(ZoneOutboxIdentity identity)
        {
            if (identity == null) throw new ArgumentNullException(nameof(identity));
            byte[] canonical = CanonicalIdentityBytes(identity);
            byte[] digest;
            using (SHA256 hash = SHA256.Create()) digest = hash.ComputeHash(canonical);
            StringBuilder name = new StringBuilder(64);
            for (int i = 0; i < digest.Length; i++) name.Append(digest[i].ToString("x2"));
            return Path.Combine(_root, name + ".outbox");
        }

        /// <summary>
        /// Resolves an existing journal only as a discovery hint. The caller must still open and
        /// validate it under the authoritative recovery lease before using any of its state.
        /// </summary>
        internal bool TryGetSafeExistingPath(ZoneOutboxIdentity identity, out string path,
            Func<string, bool> isReparsePoint = null)
        {
            path = identity == null ? string.Empty : GetPath(identity);
            if (identity == null) return false;
            Func<string, bool> reparse = isReparsePoint ?? DefaultIsReparsePoint;
            string canonical = Path.GetFullPath(path);
            string lockPath = canonical + ".lock";
            return string.Equals(canonical, path, PathComparison) &&
                string.Equals(Path.GetDirectoryName(canonical), _root, PathComparison) &&
                Directory.Exists(_root) && !ContainsReparsePoint(_root, reparse) &&
                File.Exists(canonical) && !reparse(canonical) &&
                !Directory.Exists(lockPath) && (!File.Exists(lockPath) || !reparse(lockPath));
        }

        private static string ValidateRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException(StorageRootEnvironmentVariable + " is required.");
            if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Durable outbox storage root must be an absolute path.");
            string full = Path.GetFullPath(root);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Configured durable outbox storage root does not exist.");
            string volumeRoot = Path.GetPathRoot(full);
            if (string.Equals(full, volumeRoot, StringComparison.OrdinalIgnoreCase)) return volumeRoot;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static byte[] CanonicalIdentityBytes(ZoneOutboxIdentity identity)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                WriteText(stream, identity.ZoneId); WriteInt64(stream, identity.RuntimeGeneration);
                WriteText(stream, identity.UserId); WriteInt64(stream, identity.SessionEpoch); WriteText(stream, identity.PlacementId);
                return stream.ToArray();
            }
        }

        private static void WriteText(Stream stream, string value)
        {
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(value);
            WriteInt32(stream, bytes.Length); stream.Write(bytes, 0, bytes.Length);
        }
        private static void WriteInt32(Stream stream, int value) { for (int shift = 24; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift)); }
        private static void WriteInt64(Stream stream, long value) { for (int shift = 56; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift)); }

        private static bool ContainsReparsePoint(string path, Func<string, bool> isReparsePoint)
        {
            DirectoryInfo current = new DirectoryInfo(path);
            while (current != null)
            {
                if (isReparsePoint(current.FullName)) return true;
                current = current.Parent;
            }
            return false;
        }

        private static bool DefaultIsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        private static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }
}
