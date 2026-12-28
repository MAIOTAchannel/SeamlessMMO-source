using System;
using System.Collections.Generic;
using System.IO;

namespace Seamless.ZoneProgress
{
    internal enum ZoneLifecycleRecoveryDiscoveryStatus
    {
        Complete,
        CapacityExceeded,
        UnsafeRoot,
        IoFailure,
        Ambiguous,
        /// <summary>
        /// A valid same-name sidecar belongs to another lineage id or a future generation. No candidate
        /// is published and ordinary admission must stay closed until the lineage is restored or migrated.
        /// </summary>
        LineageUnavailable
    }

    internal enum ZoneLifecycleRecoveryDiscoveryKind { Recoverable, TerminalCleanup }

    internal enum ZoneLifecycleRecoveryDiscoveryDiagnosticKind
    {
        MalformedName,
        NotAFile,
        ReparsePoint,
        InvalidFileSize,
        InvalidAuthority,
        ForeignZone,
        MissingOrUnsafeOutbox,
        DuplicateConflict,
        LineageMismatch
    }

    internal sealed class ZoneLifecycleRecoveryDiscoveryCandidate
    {
        private readonly ZoneLifecycleAuthorityProbe _authority;

        internal ZoneLifecycleRecoveryDiscoveryCandidate(ZoneLifecycleRecoveryDiscoveryKind kind,
            string authorityPath, string outboxPath, string originalAuthorityKey,
            ZoneLifecycleAuthorityProbe authority)
        {
            if (!Enum.IsDefined(typeof(ZoneLifecycleRecoveryDiscoveryKind), kind))
                throw new ArgumentOutOfRangeException(nameof(kind));
            Kind = kind;
            AuthorityPath = Path.GetFullPath(authorityPath ?? throw new ArgumentNullException(nameof(authorityPath)));
            OutboxPath = Path.GetFullPath(outboxPath ?? throw new ArgumentNullException(nameof(outboxPath)));
            OriginalAuthorityKey = originalAuthorityKey ?? throw new ArgumentNullException(nameof(originalAuthorityKey));
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
        }

        internal ZoneLifecycleRecoveryDiscoveryKind Kind { get; }
        internal string AuthorityPath { get; }
        internal string OutboxPath { get; }
        internal string OriginalAuthorityKey { get; }
        internal ZoneLifecycleAuthorityRecord Current => _authority.Current;
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => _authority.Checkpoint;
        internal string StorageIdentitySha256 => _authority.StorageIdentitySha256;
    }

    internal sealed class ZoneLifecycleRecoveryDiscoveryDiagnostic
    {
        internal ZoneLifecycleRecoveryDiscoveryDiagnostic(ZoneLifecycleRecoveryDiscoveryDiagnosticKind kind,
            string boundedFileName)
        {
            if (!Enum.IsDefined(typeof(ZoneLifecycleRecoveryDiscoveryDiagnosticKind), kind))
                throw new ArgumentOutOfRangeException(nameof(kind));
            Kind = kind;
            FileName = boundedFileName ?? string.Empty;
        }

        internal ZoneLifecycleRecoveryDiscoveryDiagnosticKind Kind { get; }
        internal string FileName { get; }
    }

    internal sealed class ZoneLifecycleRecoveryDiscoveryResult
    {
        private readonly ZoneLifecycleRecoveryDiscoveryCandidate[] _candidates;
        private readonly ZoneLifecycleRecoveryDiscoveryDiagnostic[] _diagnostics;

        internal ZoneLifecycleRecoveryDiscoveryResult(ZoneLifecycleRecoveryDiscoveryStatus status,
            List<ZoneLifecycleRecoveryDiscoveryCandidate> candidates,
            List<ZoneLifecycleRecoveryDiscoveryDiagnostic> diagnostics, int chargedEntries, long readBytes)
        {
            Status = status;
            _candidates = candidates?.ToArray() ?? Array.Empty<ZoneLifecycleRecoveryDiscoveryCandidate>();
            _diagnostics = diagnostics?.ToArray() ?? Array.Empty<ZoneLifecycleRecoveryDiscoveryDiagnostic>();
            ChargedEntries = chargedEntries;
            ReadBytes = readBytes;
        }

        internal ZoneLifecycleRecoveryDiscoveryStatus Status { get; }
        internal ZoneLifecycleRecoveryDiscoveryCandidate[] Candidates =>
            (ZoneLifecycleRecoveryDiscoveryCandidate[])_candidates.Clone();
        internal ZoneLifecycleRecoveryDiscoveryDiagnostic[] Diagnostics =>
            (ZoneLifecycleRecoveryDiscoveryDiagnostic[])_diagnostics.Clone();
        internal int ChargedEntries { get; }
        internal long ReadBytes { get; }
    }

    /// <summary>
    /// Enumerates bounded, read-only cold-recovery hints. A result never owns a lease or open file,
    /// and cannot authorize Redis, Progress, gameplay, or sidecar mutation.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryDiscovery
    {
        internal const int MaximumDiagnosticNameCharacters = 96;
        private const string AuthorityExtension = ".lifecycle";

        private readonly string _authorityRoot;
        private readonly ZoneOutboxStorageLocator _outboxLocator;
        private readonly int _maximumCandidates;
        private readonly long _maximumReadBytes;
        private readonly Func<string, bool> _isReparsePoint;

        internal ZoneLifecycleRecoveryDiscovery(string authorityRoot, ZoneOutboxStorageLocator outboxLocator,
            int maximumCandidates, long maximumReadBytes, Func<string, bool> isReparsePoint = null)
        {
            if (string.IsNullOrWhiteSpace(authorityRoot) || !Path.IsPathFullyQualified(authorityRoot))
                throw new ArgumentException("Authority root must be absolute.", nameof(authorityRoot));
            string full = Path.GetFullPath(authorityRoot);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Authority root does not exist.");
            _authorityRoot = NormalizeRoot(full);
            _outboxLocator = outboxLocator ?? throw new ArgumentNullException(nameof(outboxLocator));
            if (maximumCandidates <= 0) throw new ArgumentOutOfRangeException(nameof(maximumCandidates));
            if (maximumReadBytes < ZoneLifecycleAuthoritySidecar.FileBytes)
                throw new ArgumentOutOfRangeException(nameof(maximumReadBytes));
            _maximumCandidates = maximumCandidates;
            _maximumReadBytes = maximumReadBytes;
            _isReparsePoint = isReparsePoint ?? DefaultIsReparsePoint;
        }

        internal ZoneLifecycleRecoveryDiscoveryResult Discover(string zoneId, string zoneName, long zoneGeneration)
        {
            zoneId = ZoneLifecycleAuthorityValue.ZoneManagerId(zoneId, nameof(zoneId));
            zoneName = ZoneLifecycleAuthorityValue.Text(zoneName, nameof(zoneName));
            if (zoneGeneration <= 0) throw new ArgumentOutOfRangeException(nameof(zoneGeneration));

            var candidates = new List<ZoneLifecycleRecoveryDiscoveryCandidate>(_maximumCandidates);
            var diagnostics = new List<ZoneLifecycleRecoveryDiscoveryDiagnostic>(_maximumCandidates);
            var byOriginalAuthority = new Dictionary<string, ZoneLifecycleRecoveryDiscoveryCandidate>(StringComparer.Ordinal);
            int charged = 0;
            long readBytes = 0;
            bool lineageUnavailable = false;

            try
            {
                if (!Directory.Exists(_authorityRoot) || ContainsReparsePoint(_authorityRoot))
                    return Failure(ZoneLifecycleRecoveryDiscoveryStatus.UnsafeRoot, charged, readBytes);

                foreach (FileSystemInfo entry in new DirectoryInfo(_authorityRoot)
                    .EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
                {
                    if (!entry.Name.EndsWith(AuthorityExtension, StringComparison.OrdinalIgnoreCase)) continue;
                    charged++;
                    if (charged > _maximumCandidates)
                        return Failure(ZoneLifecycleRecoveryDiscoveryStatus.CapacityExceeded, charged, readBytes);

                    if (!IsCanonicalAuthorityName(entry.Name))
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MalformedName, entry.Name);
                        continue;
                    }
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.NotAFile, entry.Name);
                        continue;
                    }
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || _isReparsePoint(entry.FullName))
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ReparsePoint, entry.Name);
                        continue;
                    }

                    long length = ((FileInfo)entry).Length;
                    if (length != ZoneLifecycleAuthoritySidecar.FileBytes)
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.InvalidFileSize, entry.Name);
                        continue;
                    }
                    if (readBytes > _maximumReadBytes - length)
                        return Failure(ZoneLifecycleRecoveryDiscoveryStatus.CapacityExceeded, charged, readBytes);
                    readBytes += length;

                    ZoneLifecycleAuthorityLoad load = ZoneLifecycleAuthoritySidecar.ProbeExisting(
                        _authorityRoot, entry.FullName, out ZoneLifecycleAuthorityProbe authority, _isReparsePoint);
                    if (load != ZoneLifecycleAuthorityLoad.Valid)
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.InvalidAuthority, entry.Name);
                        continue;
                    }

                    // Only a different Zone name is an ignorable foreign file. A same-name record from another
                    // lineage id or a generation later than the current registration means the stable lineage
                    // was lost or replaced; it is never a candidate and never ignorable.
                    ZoneLifecycleFullC2 c2 = authority.Current.OriginalC2;
                    if (c2.ZoneName != zoneName)
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ForeignZone, entry.Name);
                        continue;
                    }
                    if (c2.ZoneId != zoneId || c2.ZoneGeneration <= 0 || c2.ZoneGeneration > zoneGeneration)
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.LineageMismatch, entry.Name);
                        lineageUnavailable = true;
                        continue;
                    }

                    var outboxIdentity = new ZoneOutboxIdentity(c2.ZoneId, c2.ZoneGeneration,
                        c2.UserId, c2.SessionEpoch, c2.PlacementId);
                    if (!_outboxLocator.TryGetSafeExistingPath(outboxIdentity, out string outboxPath, _isReparsePoint))
                    {
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MissingOrUnsafeOutbox, entry.Name);
                        continue;
                    }

                    string originalKey = ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(c2);
                    ZoneLifecycleRecoveryDiscoveryKind kind = c2 != null &&
                        authority.Current.Phase == ZoneLifecycleAuthorityPhase.Confirmed &&
                        authority.Current.Correlations.RecoveryId.Length == 0
                        ? ZoneLifecycleRecoveryDiscoveryKind.TerminalCleanup
                        : ZoneLifecycleRecoveryDiscoveryKind.Recoverable;
                    var candidate = new ZoneLifecycleRecoveryDiscoveryCandidate(kind, entry.FullName,
                        outboxPath, originalKey, authority);

                    if (byOriginalAuthority.TryGetValue(originalKey, out ZoneLifecycleRecoveryDiscoveryCandidate existing))
                    {
                        if (Same(existing, candidate)) continue;
                        AddDiagnostic(diagnostics, ZoneLifecycleRecoveryDiscoveryDiagnosticKind.DuplicateConflict, entry.Name);
                        return new ZoneLifecycleRecoveryDiscoveryResult(ZoneLifecycleRecoveryDiscoveryStatus.Ambiguous,
                            new List<ZoneLifecycleRecoveryDiscoveryCandidate>(), diagnostics, charged, readBytes);
                    }
                    byOriginalAuthority.Add(originalKey, candidate);
                    candidates.Add(candidate);
                }
                if (lineageUnavailable)
                    return new ZoneLifecycleRecoveryDiscoveryResult(ZoneLifecycleRecoveryDiscoveryStatus.LineageUnavailable,
                        new List<ZoneLifecycleRecoveryDiscoveryCandidate>(), diagnostics, charged, readBytes);
                return new ZoneLifecycleRecoveryDiscoveryResult(ZoneLifecycleRecoveryDiscoveryStatus.Complete,
                    candidates, diagnostics, charged, readBytes);
            }
            catch (UnauthorizedAccessException) { return Failure(ZoneLifecycleRecoveryDiscoveryStatus.IoFailure, charged, readBytes); }
            catch (IOException) { return Failure(ZoneLifecycleRecoveryDiscoveryStatus.IoFailure, charged, readBytes); }
        }

        private ZoneLifecycleRecoveryDiscoveryResult Failure(ZoneLifecycleRecoveryDiscoveryStatus status,
            int chargedEntries, long readBytes) => new ZoneLifecycleRecoveryDiscoveryResult(status,
                new List<ZoneLifecycleRecoveryDiscoveryCandidate>(),
                new List<ZoneLifecycleRecoveryDiscoveryDiagnostic>(), chargedEntries, readBytes);

        private static bool Same(ZoneLifecycleRecoveryDiscoveryCandidate left,
            ZoneLifecycleRecoveryDiscoveryCandidate right)
        {
            ZoneLifecycleAuthorityCheckpointProof a = left.Checkpoint, b = right.Checkpoint;
            return left.Kind == right.Kind && left.AuthorityPath == right.AuthorityPath &&
                left.OutboxPath == right.OutboxPath && left.StorageIdentitySha256 == right.StorageIdentitySha256 &&
                a.CurrentGeneration == b.CurrentGeneration && a.CurrentSha256 == b.CurrentSha256 &&
                a.HasPrevious == b.HasPrevious && (!a.HasPrevious ||
                    a.PreviousGeneration == b.PreviousGeneration && a.PreviousSha256 == b.PreviousSha256);
        }

        private static void AddDiagnostic(List<ZoneLifecycleRecoveryDiscoveryDiagnostic> values,
            ZoneLifecycleRecoveryDiscoveryDiagnosticKind kind, string fileName)
        {
            string bounded = fileName ?? string.Empty;
            if (bounded.Length > MaximumDiagnosticNameCharacters)
                bounded = bounded.Substring(0, MaximumDiagnosticNameCharacters);
            values.Add(new ZoneLifecycleRecoveryDiscoveryDiagnostic(kind, bounded));
        }

        private static bool IsCanonicalAuthorityName(string value)
        {
            if (value == null || value.Length != 64 + AuthorityExtension.Length ||
                !value.EndsWith(AuthorityExtension, StringComparison.Ordinal)) return false;
            for (int i = 0; i < 64; i++)
                if (!((value[i] >= '0' && value[i] <= '9') || (value[i] >= 'a' && value[i] <= 'f'))) return false;
            return true;
        }

        private bool ContainsReparsePoint(string path)
        {
            DirectoryInfo current = new DirectoryInfo(path);
            while (current != null)
            {
                if (_isReparsePoint(current.FullName)) return true;
                current = current.Parent;
            }
            return false;
        }

        private static bool DefaultIsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        private static string NormalizeRoot(string full)
        {
            string volume = Path.GetPathRoot(full);
            return string.Equals(full, volume, PathComparison)
                ? volume
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }
}
