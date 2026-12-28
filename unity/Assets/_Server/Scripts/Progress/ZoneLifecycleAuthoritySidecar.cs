using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.ZoneProgress
{
    internal enum ZoneLifecycleAuthorityLoad { Valid, RecoveryRequired, HardCorruption }

    /// <summary>
    /// Read-only discovery hint decoded by the same parser used by an authoritative open. It owns no
    /// lease or file handle; recovery must still reopen the sidecar and outbox under exclusive ownership.
    /// </summary>
    internal sealed class ZoneLifecycleAuthorityProbe
    {
        internal ZoneLifecycleAuthorityProbe(ZoneLifecycleAuthorityRecord current,
            ZoneLifecycleAuthorityCheckpointProof checkpoint, string storageIdentitySha256)
        {
            Current = current ?? throw new ArgumentNullException(nameof(current));
            _checkpoint = checkpoint?.Copy() ?? throw new ArgumentNullException(nameof(checkpoint));
            StorageIdentitySha256 = ZoneLifecycleAuthorityValue.Hash(
                storageIdentitySha256, false, nameof(storageIdentitySha256));
        }

        private readonly ZoneLifecycleAuthorityCheckpointProof _checkpoint;
        internal ZoneLifecycleAuthorityRecord Current { get; }
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => _checkpoint.Copy();
        internal string StorageIdentitySha256 { get; }
    }

    /// <summary>
    /// Defensive, read-only evidence for the newest valid authority slot and, when present, its
    /// immediately preceding valid slot. The preceding slot can prove a lagging database
    /// checkpoint; it never changes which record is current.
    /// </summary>
    internal sealed class ZoneLifecycleAuthorityCheckpointProof
    {
        private readonly byte[] _currentBytes, _previousBytes;

        internal ZoneLifecycleAuthorityCheckpointProof(ZoneLifecycleAuthorityRecord current,
            byte[] currentBytes, byte[] currentHash, ZoneLifecycleAuthorityRecord previous,
            byte[] previousBytes, byte[] previousHash)
        {
            CurrentGeneration = current?.Generation ?? throw new ArgumentNullException(nameof(current));
            _currentBytes = ZoneLifecycleAuthorityValue.Copy(currentBytes ?? throw new ArgumentNullException(nameof(currentBytes)));
            if (currentHash == null) throw new ArgumentNullException(nameof(currentHash));
            if (!ZoneLifecycleAuthorityValue.BytesEqual(_currentBytes, ZoneLifecycleAuthorityCodec.Encode(current)) ||
                !ZoneLifecycleAuthorityValue.BytesEqual(currentHash, ZoneLifecycleAuthorityValue.Sha256(_currentBytes)))
                throw new ArgumentException("Current checkpoint proof bytes or hash differ from the record.");
            CurrentSha256 = ZoneLifecycleAuthorityValue.LowerHex(currentHash);
            if (previous == null)
            {
                if (previousBytes != null || previousHash != null) throw new ArgumentException("Incomplete previous checkpoint proof.");
                return;
            }
            if (previous.Generation >= CurrentGeneration || !ZoneLifecycleAuthorityValidator.IsLegalDescendant(previous, current))
                throw new ArgumentException("Previous checkpoint proof is not the current record's legal predecessor.");
            PreviousGeneration = previous.Generation;
            _previousBytes = ZoneLifecycleAuthorityValue.Copy(previousBytes ?? throw new ArgumentNullException(nameof(previousBytes)));
            if (previousHash == null) throw new ArgumentNullException(nameof(previousHash));
            if (!ZoneLifecycleAuthorityValue.BytesEqual(_previousBytes, ZoneLifecycleAuthorityCodec.Encode(previous)) ||
                !ZoneLifecycleAuthorityValue.BytesEqual(previousHash, ZoneLifecycleAuthorityValue.Sha256(_previousBytes)))
                throw new ArgumentException("Previous checkpoint proof bytes or hash differ from the record.");
            PreviousSha256 = ZoneLifecycleAuthorityValue.LowerHex(previousHash);
        }

        private ZoneLifecycleAuthorityCheckpointProof(long currentGeneration, byte[] currentBytes, string currentSha256,
            long previousGeneration, byte[] previousBytes, string previousSha256)
        {
            CurrentGeneration = currentGeneration; _currentBytes = ZoneLifecycleAuthorityValue.Copy(currentBytes);
            CurrentSha256 = currentSha256; PreviousGeneration = previousGeneration;
            _previousBytes = previousBytes == null ? null : ZoneLifecycleAuthorityValue.Copy(previousBytes); PreviousSha256 = previousSha256;
        }

        internal long CurrentGeneration { get; }
        internal byte[] CurrentBytes => ZoneLifecycleAuthorityValue.Copy(_currentBytes);
        internal string CurrentSha256 { get; }
        internal bool HasPrevious => _previousBytes != null;
        internal long PreviousGeneration { get; }
        internal byte[] PreviousBytes => _previousBytes == null ? null : ZoneLifecycleAuthorityValue.Copy(_previousBytes);
        internal string PreviousSha256 { get; }
        internal ZoneLifecycleAuthorityCheckpointProof Copy() => new ZoneLifecycleAuthorityCheckpointProof(CurrentGeneration,
            _currentBytes, CurrentSha256, PreviousGeneration, _previousBytes, PreviousSha256);
    }

    internal interface IZoneLifecycleAuthorityLease
    {
        ZoneLifecyclePlacementIdentity Identity { get; }
        ZoneLifecycleLeaseMode Mode { get; }
        long FencingToken { get; }
        bool IsCurrent { get; }
    }

    internal interface IZoneLifecycleAuthorityWriteFaultInjector
    {
        void AfterFlush(int boundary);
    }

    internal sealed class ZoneLifecycleAuthorityPersistedButFencedException : InvalidOperationException
    {
        internal ZoneLifecycleAuthorityPersistedButFencedException(int boundary)
            : base("Lifecycle authority lost its lease at durable boundary " + boundary + ".") { Boundary = boundary; }
        internal int Boundary { get; }
    }

    /// <summary>
    /// Holds the placement metadata writer and OS file lock. Existing authority is opened explicitly;
    /// only CreateAuthorized can create a new file.
    /// </summary>
    internal sealed class ZoneLifecycleAuthoritySidecar : IDisposable
    {
        private static readonly byte[] HeaderMagic = Encoding.ASCII.GetBytes("ZLAUTHH1");
        private static readonly byte[] FooterMagic = Encoding.ASCII.GetBytes("ZLAUTHF1");
        private const int FormatVersion = 1;
        private const int HeaderBytes = 64;
        private const int FooterBytes = 132;
        private const int FooterHashOffset = 100;
        private const int FooterMarker = unchecked((int)0xC04D17ED);
        internal static readonly int MaximumEncodedAuthorityRecordBytes = ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
        internal static readonly int SlotBytes = checked(HeaderBytes + MaximumEncodedAuthorityRecordBytes + FooterBytes);
        internal static readonly long FileBytes = checked((long)SlotBytes * 2L);

        private readonly string _root;
        private readonly string _path;
        private readonly ZoneLifecyclePlacementIdentity _identity;
        private readonly byte[] _identityHash;
        private readonly IZoneLifecycleAuthorityWriteFaultInjector _faults;
        private readonly Func<string, bool> _isReparsePoint;
        private FileStream _stream;
        private ZoneLifecycleAuthorityRecord _current;
        private ZoneLifecycleAuthorityCheckpointProof _checkpointProof;
        private int _activeSlot = -1;

        internal ZoneLifecycleAuthoritySidecar(string root, ZoneLifecyclePlacementIdentity identity, int maximumAuthorities,
            long diskBudgetBytes, IZoneLifecycleAuthorityWriteFaultInjector faults = null, Func<string, bool> isReparsePoint = null)
        {
            ValidateCapacity(maximumAuthorities, diskBudgetBytes);
            _root = ValidateRoot(root);
            _identity = identity?.Copy() ?? throw new ArgumentNullException(nameof(identity));
            _identityHash = ZoneLifecycleAuthorityValue.Sha256(ZoneLifecycleAuthorityCodec.EncodeStorageIdentity(_identity));
            _path = Path.Combine(_root, ZoneLifecycleAuthorityValue.LowerHex(_identityHash) + ".lifecycle");
            _faults = faults;
            _isReparsePoint = isReparsePoint ?? DefaultIsReparsePoint;
        }

        internal string PathForTests => _path;
        /// <summary>Sidecar file path; deleted by recovery completion only after this sidecar is closed.</summary>
        internal string StoragePath => _path;
        internal ZoneLifecycleAuthorityRecord Current => _current;
        internal ZoneLifecycleAuthorityCheckpointProof CaptureCheckpointProof()
        {
            if (_stream == null || _current == null || _checkpointProof == null) throw new InvalidOperationException("Authority sidecar is not open.");
            return _checkpointProof.Copy();
        }

        internal static long RequiredDiskBytes(int maximumAuthorities)
        {
            if (maximumAuthorities <= 0) throw new ArgumentOutOfRangeException(nameof(maximumAuthorities));
            return checked(FileBytes * maximumAuthorities);
        }

        internal static void ValidateCapacity(int maximumAuthorities, long diskBudgetBytes)
        {
            if (diskBudgetBytes <= 0 || RequiredDiskBytes(maximumAuthorities) > diskBudgetBytes)
                throw new ArgumentOutOfRangeException(nameof(diskBudgetBytes), "Lifecycle authority capacity exceeds the configured disk budget.");
        }

        internal ZoneLifecycleAuthorityLoad OpenExisting(out ZoneLifecycleAuthorityRecord record)
        {
            EnsureNotOpen(); record = null;
            if (!ValidateStoragePath()) return ZoneLifecycleAuthorityLoad.HardCorruption;
            if (!File.Exists(_path)) return ZoneLifecycleAuthorityLoad.RecoveryRequired;
            if (_isReparsePoint(_path)) return ZoneLifecycleAuthorityLoad.HardCorruption;
            FileStream opened = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
            try
            {
                ZoneLifecycleAuthorityLoad result = Load(opened, out SlotRead selected, out SlotRead previous, out int slot);
                if (result != ZoneLifecycleAuthorityLoad.Valid) return result;
                _stream = opened; opened = null; _current = selected.Record; _activeSlot = slot;
                _checkpointProof = Proof(selected, previous); record = selected.Record;
                return ZoneLifecycleAuthorityLoad.Valid;
            }
            finally { opened?.Dispose(); }
        }

        internal static ZoneLifecycleAuthorityLoad ProbeExisting(string root, string path,
            out ZoneLifecycleAuthorityProbe probe, Func<string, bool> isReparsePoint = null)
        {
            probe = null;
            string canonicalRoot = ValidateRoot(root);
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Authority path is required.", nameof(path));
            string canonicalPath = Path.GetFullPath(path);
            StringComparison comparison = PathComparison;
            if (!string.Equals(canonicalPath, path, comparison) ||
                !string.Equals(Path.GetDirectoryName(canonicalPath), canonicalRoot, comparison) ||
                !TryStorageIdentityHash(Path.GetFileName(canonicalPath), out byte[] identityHash))
                return ZoneLifecycleAuthorityLoad.HardCorruption;
            Func<string, bool> reparse = isReparsePoint ?? DefaultIsReparsePoint;
            if (ContainsReparsePoint(canonicalRoot, reparse) || !File.Exists(canonicalPath) || reparse(canonicalPath))
                return ZoneLifecycleAuthorityLoad.HardCorruption;

            using (FileStream stream = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 4096, FileOptions.SequentialScan))
            {
                ZoneLifecycleAuthorityLoad result = Load(stream, null, identityHash,
                    out SlotRead selected, out SlotRead previous, out _);
                if (result != ZoneLifecycleAuthorityLoad.Valid) return result;
                probe = new ZoneLifecycleAuthorityProbe(selected.Record, Proof(selected, previous),
                    ZoneLifecycleAuthorityValue.LowerHex(identityHash));
                return ZoneLifecycleAuthorityLoad.Valid;
            }
        }

        internal void CreateAuthorized(ZoneLifecycleAuthorityRecord initial, IZoneLifecycleAuthorityLease lease)
        {
            EnsureNotOpen();
            if (initial == null || initial.Generation != 1 || initial.Phase != ZoneLifecycleAuthorityPhase.ReadyAuthorized ||
                initial.PermitPhase != ZoneLifecyclePermitPhase.None || initial.OperationIntent != ZoneLifecycleOperationIntent.None ||
                initial.RecoveryAction != ZoneLifecycleRecoveryAction.None || initial.Receipt != null ||
                initial.Outbox.SealState != ZoneLifecycleOutboxSealState.NeverOpened)
                throw new ArgumentException("Initial authority must be a clean ReadyAuthorized generation one.", nameof(initial));
            ValidateLease(lease, initial, true);
            if (!ValidateStoragePath() || File.Exists(_path)) throw new IOException("Authority already exists or its path is unsafe.");
            FileStream opened = new FileStream(_path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
            try
            {
                opened.SetLength(FileBytes); _stream = opened; opened = null;
                PersistToSlot(initial, lease, 0); _current = initial; _activeSlot = 0;
                _checkpointProof = Proof(initial, null);
            }
            catch { _stream?.Dispose(); _stream = null; _current = null; _checkpointProof = null; _activeSlot = -1; throw; }
            finally { opened?.Dispose(); }
        }

        internal void Persist(ZoneLifecycleAuthorityRecord next, IZoneLifecycleAuthorityLease lease)
        {
            if (_stream == null || _current == null) throw new InvalidOperationException("OpenExisting or CreateAuthorized is required.");
            if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(_current, next)) throw new InvalidOperationException("Authority update is not a legal descendant.");
            ValidateLease(lease, next, false);
            if (!ValidateStoragePath() || !File.Exists(_path) || _isReparsePoint(_path)) throw new InvalidDataException("Authority path changed.");
            int inactive = 1 - _activeSlot;
            ZoneLifecycleAuthorityRecord previous = _current;
            try
            {
                PersistToSlot(next, lease, inactive); _current = next; _activeSlot = inactive;
                _checkpointProof = Proof(next, previous);
            }
            catch { Dispose(); throw; }
        }

        private void PersistToSlot(ZoneLifecycleAuthorityRecord value, IZoneLifecycleAuthorityLease lease, int slot)
        {
            byte[] body = ZoneLifecycleAuthorityCodec.Encode(value);
            if (body.Length > MaximumEncodedAuthorityRecordBytes) throw new InvalidOperationException("Authority codec exceeded its derived bound.");
            byte[] bodyHash = ZoneLifecycleAuthorityValue.Sha256(body);
            long slotOffset = checked((long)slot * SlotBytes);

            DurableBoundary(lease, value, 1, slotOffset + SlotBytes - FooterBytes, new byte[FooterBytes]);

            byte[] bodyArea = new byte[checked(HeaderBytes + MaximumEncodedAuthorityRecordBytes)];
            WriteHeader(bodyArea, body.Length, value.Generation, _identityHash);
            Buffer.BlockCopy(body, 0, bodyArea, HeaderBytes, body.Length);
            DurableBoundary(lease, value, 2, slotOffset, bodyArea);

            DurableBoundary(lease, value, 3, slotOffset + SlotBytes - FooterBytes,
                BuildFooter(body.Length, value.Generation, _identityHash, bodyHash));
        }

        private void DurableBoundary(IZoneLifecycleAuthorityLease lease, ZoneLifecycleAuthorityRecord value,
            int boundary, long offset, byte[] bytes)
        {
            ValidateLease(lease, value, false);
            _stream.Position = offset; _stream.Write(bytes, 0, bytes.Length); _stream.Flush(true);
            _faults?.AfterFlush(boundary);
            if (!lease.IsCurrent) throw new ZoneLifecycleAuthorityPersistedButFencedException(boundary);
        }

        private ZoneLifecycleAuthorityLoad Load(FileStream stream, out SlotRead selected, out SlotRead previous, out int selectedSlot)
            => Load(stream, _identity, _identityHash, out selected, out previous, out selectedSlot);

        private static ZoneLifecycleAuthorityLoad Load(FileStream stream,
            ZoneLifecyclePlacementIdentity expectedIdentity, byte[] expectedIdentityHash,
            out SlotRead selected, out SlotRead previous, out int selectedSlot)
        {
            selected = default; previous = default; selectedSlot = -1;
            if (stream.Length != FileBytes) return stream.Length == 0 ? ZoneLifecycleAuthorityLoad.RecoveryRequired : ZoneLifecycleAuthorityLoad.HardCorruption;
            SlotRead first = ReadSlot(stream, 0, expectedIdentity, expectedIdentityHash),
                second = ReadSlot(stream, 1, expectedIdentity, expectedIdentityHash);
            if (first.State == SlotState.HardCorruption || second.State == SlotState.HardCorruption) return ZoneLifecycleAuthorityLoad.HardCorruption;
            if (first.State != SlotState.Valid && second.State != SlotState.Valid) return ZoneLifecycleAuthorityLoad.RecoveryRequired;
            if (first.State == SlotState.Valid && second.State == SlotState.Valid && first.Record.Generation == second.Record.Generation)
            {
                if (!ZoneLifecycleAuthorityValue.BytesEqual(first.BodyHash, second.BodyHash)) return ZoneLifecycleAuthorityLoad.HardCorruption;
                selectedSlot = 0; selected = first; return ZoneLifecycleAuthorityLoad.Valid;
            }
            if (first.State == SlotState.Valid && second.State == SlotState.Valid)
            {
                ZoneLifecycleAuthorityRecord older = first.Record.Generation < second.Record.Generation ? first.Record : second.Record;
                ZoneLifecycleAuthorityRecord newer = first.Record.Generation < second.Record.Generation ? second.Record : first.Record;
                if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(older, newer)) return ZoneLifecycleAuthorityLoad.HardCorruption;
            }
            selectedSlot = second.State != SlotState.Valid || first.State == SlotState.Valid && first.Record.Generation > second.Record.Generation ? 0 : 1;
            selected = selectedSlot == 0 ? first : second;
            SlotRead other = selectedSlot == 0 ? second : first;
            if (other.State == SlotState.Valid) previous = other;
            return ZoneLifecycleAuthorityLoad.Valid;
        }

        private static SlotRead ReadSlot(FileStream stream, int slot,
            ZoneLifecyclePlacementIdentity expectedIdentity, byte[] expectedIdentityHash)
        {
            long offset = checked((long)slot * SlotBytes);
            byte[] footer = ReadAt(stream, offset + SlotBytes - FooterBytes, FooterBytes);
            if (!TryReadFooter(footer, out int length, out long generation, out byte[] identityHash, out byte[] bodyHash)) return SlotRead.Torn;
            if (!ZoneLifecycleAuthorityValue.BytesEqual(identityHash, expectedIdentityHash) || length < 1 || length > MaximumEncodedAuthorityRecordBytes || generation <= 0) return SlotRead.Hard;
            byte[] header = ReadAt(stream, offset, HeaderBytes);
            if (!TryReadHeader(header, length, generation, identityHash)) return SlotRead.Hard;
            byte[] body = ReadAt(stream, offset + HeaderBytes, length);
            if (!ZoneLifecycleAuthorityValue.BytesEqual(ZoneLifecycleAuthorityValue.Sha256(body), bodyHash)) return SlotRead.Hard;
            if (!ZoneLifecycleAuthorityCodec.TryDecode(body, out ZoneLifecycleAuthorityRecord decoded) || decoded.Generation != generation ||
                (expectedIdentity != null && !decoded.OriginalC2.PlacementIdentity().Equals(expectedIdentity)) ||
                !ZoneLifecycleAuthorityValue.BytesEqual(identityHash, ZoneLifecycleAuthorityValue.Sha256(
                    ZoneLifecycleAuthorityCodec.EncodeStorageIdentity(decoded.OriginalC2.PlacementIdentity()))) ||
                !ZoneLifecycleAuthorityValue.BytesEqual(body, ZoneLifecycleAuthorityCodec.Encode(decoded))) return SlotRead.Hard;
            return new SlotRead(SlotState.Valid, decoded, body, bodyHash);
        }

        private static ZoneLifecycleAuthorityCheckpointProof Proof(SlotRead current, SlotRead previous)
            => new ZoneLifecycleAuthorityCheckpointProof(current.Record, current.Body, current.BodyHash,
                previous.State == SlotState.Valid ? previous.Record : null,
                previous.State == SlotState.Valid ? previous.Body : null,
                previous.State == SlotState.Valid ? previous.BodyHash : null);

        private static ZoneLifecycleAuthorityCheckpointProof Proof(ZoneLifecycleAuthorityRecord current, ZoneLifecycleAuthorityRecord previous)
        {
            byte[] currentBytes = ZoneLifecycleAuthorityCodec.Encode(current);
            byte[] previousBytes = previous == null ? null : ZoneLifecycleAuthorityCodec.Encode(previous);
            return new ZoneLifecycleAuthorityCheckpointProof(current, currentBytes, ZoneLifecycleAuthorityValue.Sha256(currentBytes), previous,
                previousBytes, previousBytes == null ? null : ZoneLifecycleAuthorityValue.Sha256(previousBytes));
        }

        private static void WriteHeader(byte[] headerAndBody, int length, long generation, byte[] identityHash)
        {
            Buffer.BlockCopy(HeaderMagic, 0, headerAndBody, 0, HeaderMagic.Length);
            BinaryPrimitives.WriteInt32BigEndian(headerAndBody.AsSpan(8, 4), FormatVersion);
            BinaryPrimitives.WriteInt32BigEndian(headerAndBody.AsSpan(12, 4), HeaderBytes);
            BinaryPrimitives.WriteInt32BigEndian(headerAndBody.AsSpan(16, 4), length);
            BinaryPrimitives.WriteInt64BigEndian(headerAndBody.AsSpan(20, 8), generation);
            Buffer.BlockCopy(identityHash, 0, headerAndBody, 28, 32);
        }

        private static bool TryReadHeader(byte[] header, int length, long generation, byte[] identityHash)
        {
            if (header.Length != HeaderBytes || !header.AsSpan(0, 8).SequenceEqual(HeaderMagic) || BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8, 4)) != FormatVersion || BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12, 4)) != HeaderBytes || BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)) != length || BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(20, 8)) != generation || !header.AsSpan(28, 32).SequenceEqual(identityHash)) return false;
            for (int i = 60; i < HeaderBytes; i++) if (header[i] != 0) return false;
            return true;
        }

        private static byte[] BuildFooter(int length, long generation, byte[] identityHash, byte[] bodyHash)
        {
            byte[] footer = new byte[FooterBytes]; Buffer.BlockCopy(FooterMagic, 0, footer, 0, 8);
            BinaryPrimitives.WriteInt32BigEndian(footer.AsSpan(8, 4), FormatVersion); BinaryPrimitives.WriteInt32BigEndian(footer.AsSpan(12, 4), FooterBytes);
            BinaryPrimitives.WriteInt32BigEndian(footer.AsSpan(16, 4), length); BinaryPrimitives.WriteInt64BigEndian(footer.AsSpan(24, 8), generation);
            Buffer.BlockCopy(identityHash, 0, footer, 32, 32); Buffer.BlockCopy(bodyHash, 0, footer, 64, 32);
            BinaryPrimitives.WriteInt32BigEndian(footer.AsSpan(96, 4), FooterMarker);
            byte[] footerHash = FooterHash(footer); Buffer.BlockCopy(footerHash, 0, footer, FooterHashOffset, footerHash.Length); return footer;
        }

        private static bool TryReadFooter(byte[] footer, out int length, out long generation, out byte[] identityHash, out byte[] bodyHash)
        {
            length = 0; generation = 0; identityHash = bodyHash = null;
            if (footer.Length != FooterBytes || !footer.AsSpan(0, 8).SequenceEqual(FooterMagic) || BinaryPrimitives.ReadInt32BigEndian(footer.AsSpan(8, 4)) != FormatVersion || BinaryPrimitives.ReadInt32BigEndian(footer.AsSpan(12, 4)) != FooterBytes || BinaryPrimitives.ReadInt32BigEndian(footer.AsSpan(96, 4)) != FooterMarker || !footer.AsSpan(FooterHashOffset, 32).SequenceEqual(FooterHash(footer))) return false;
            for (int i = 20; i < 24; i++) if (footer[i] != 0) return false;
            length = BinaryPrimitives.ReadInt32BigEndian(footer.AsSpan(16, 4)); generation = BinaryPrimitives.ReadInt64BigEndian(footer.AsSpan(24, 8));
            identityHash = footer.AsSpan(32, 32).ToArray(); bodyHash = footer.AsSpan(64, 32).ToArray(); return true;
        }

        private static byte[] FooterHash(byte[] footer)
        {
            return ZoneLifecycleAuthorityValue.Sha256(footer.AsSpan(0, FooterHashOffset).ToArray());
        }

        private static byte[] ReadAt(FileStream stream, long offset, int count)
        {
            byte[] bytes = new byte[count]; stream.Position = offset; int read = 0;
            while (read < count) { int current = stream.Read(bytes, read, count - read); if (current == 0) throw new EndOfStreamException(); read += current; }
            return bytes;
        }

        private void ValidateLease(IZoneLifecycleAuthorityLease lease, ZoneLifecycleAuthorityRecord record, bool initial)
        {
            if (lease == null || !lease.IsCurrent || lease.FencingToken <= 0 || !lease.Identity.Equals(_identity) || !record.OriginalC2.PlacementIdentity().Equals(_identity)) throw new InvalidOperationException("Current exact placement lease is required.");
            if (initial && (record.OriginalLease.FencingToken != lease.FencingToken || record.OriginalLease.Mode != lease.Mode || !record.OriginalLease.Identity.Equals(lease.Identity))) throw new InvalidOperationException("Initial authority must bind the creating lease exactly.");
        }

        private bool ValidateStoragePath()
        {
            if (!Directory.Exists(_root) || ContainsReparsePoint(_root)) return false;
            string canonical = Path.GetFullPath(_path); string parent = Path.GetDirectoryName(canonical);
            return string.Equals(canonical, _path, PathComparison) && string.Equals(parent, _root, PathComparison) &&
                (!File.Exists(canonical) || !_isReparsePoint(canonical));
        }

        private bool ContainsReparsePoint(string path) => ContainsReparsePoint(path, _isReparsePoint);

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

        private static bool TryStorageIdentityHash(string fileName, out byte[] hash)
        {
            hash = null;
            if (fileName == null || fileName.Length != 64 + ".lifecycle".Length ||
                !fileName.EndsWith(".lifecycle", StringComparison.Ordinal)) return false;
            byte[] value = new byte[32];
            for (int i = 0; i < value.Length; i++)
            {
                int high = Hex(fileName[i * 2]), low = Hex(fileName[i * 2 + 1]);
                if (high < 0 || low < 0) return false;
                value[i] = (byte)((high << 4) | low);
            }
            hash = value; return true;
        }

        private static int Hex(char value) => value >= '0' && value <= '9' ? value - '0' :
            value >= 'a' && value <= 'f' ? value - 'a' + 10 : -1;

        private static string ValidateRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new ArgumentException("Authority root must be absolute.", nameof(root));
            string full = Path.GetFullPath(root); if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Authority root does not exist.");
            string volume = Path.GetPathRoot(full); return string.Equals(full, volume, PathComparison) ? volume : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static bool DefaultIsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        private void EnsureNotOpen() { if (_stream != null) throw new InvalidOperationException("Authority sidecar is already open."); }
        public void Dispose() { _stream?.Dispose(); _stream = null; _current = null; _checkpointProof = null; _activeSlot = -1; }

        private enum SlotState { Torn, Valid, HardCorruption }
        private readonly struct SlotRead
        {
            internal static SlotRead Torn => new SlotRead(SlotState.Torn, null, null, null); internal static SlotRead Hard => new SlotRead(SlotState.HardCorruption, null, null, null);
            internal SlotRead(SlotState state, ZoneLifecycleAuthorityRecord record, byte[] body, byte[] bodyHash) { State = state; Record = record; Body = body; BodyHash = bodyHash; }
            internal SlotState State { get; } internal ZoneLifecycleAuthorityRecord Record { get; } internal byte[] Body { get; } internal byte[] BodyHash { get; }
        }
    }
}
