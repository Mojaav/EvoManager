// Native C# reader and writer for Assetto Corsa EVO .kspkg packages.
// Derived from ACECM (Assetto Corsa EVO Content Manager) `src/io/kspkg.rs`
// by WhoaThatCombo, licensed under the GNU General Public License v3.0 (GPL-3.0-or-later).

using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EvoManager.Services;

public enum KspkgEntryKind : ushort
{
    /// <summary>Stored unencrypted in the data region (e.g. <c>.texturemips</c> streamed straight to the GPU).</summary>
    Plain = 0,

    /// <summary>Directory record (<c>Size == 0</c>, <c>Offset == 0</c>).</summary>
    Directory = 1,

    /// <summary>Stored XOR-encrypted with <see cref="KspkgArchive.EngineKey"/> starting at phase 0.</summary>
    Encrypted = 0x100
}

public readonly record struct KspkgEntry(
    string Path,
    ulong Offset,
    uint Size,
    ushort Kind,
    ulong EntryId)
{
    public KspkgEntryKind EntryKind => (KspkgEntryKind)Kind;
    public bool IsDirectory => Kind == (ushort)KspkgEntryKind.Directory;
    public bool IsPlain => Kind == (ushort)KspkgEntryKind.Plain;
    public bool IsEncrypted => !IsDirectory && !IsPlain;
}

/// <summary>
/// Random-access reader for Assetto Corsa EVO <c>.kspkg</c> archives.
/// Only the trailing 64 MiB index table is read into memory on open; file payloads are
/// streamed on demand via <see cref="RandomAccess"/> without mapping or buffering the full archive.
/// </summary>
public sealed class KspkgArchive : IDisposable
{
    public const int BucketSize = 256;
    public const int TableSize = 64 * 1024 * 1024;
    public const int MaxBuckets = TableSize / BucketSize;
    public const int MaxPathByteLength = BucketSize - 33;

    private const ulong EngineKeyWord = 0x9F9721A97D1135C1UL;
    private const ulong FnvOffsetBasis = 0xCBF29CE484222325UL;
    private const ulong FnvPrime = 0x00000100000001B3UL;

    private readonly FileStream _stream;
    private readonly KspkgEntry[] _entries;
    private readonly KspkgEntry[] _sortedById;
    private volatile bool _disposed;

    public static ReadOnlySpan<byte> EngineKey => [0xc1, 0x35, 0x11, 0x7d, 0xa9, 0x21, 0x97, 0x9f];

    public string FilePath { get; }
    public long ArchiveLength { get; }

    /// <summary>All non-empty records in the trailing 64 MiB table (both files and <c>kind == 1</c> directories).</summary>
    public IReadOnlyList<KspkgEntry> Entries => _entries;

    /// <summary>All file records (excluding <c>kind == 1</c> directory records).</summary>
    public IEnumerable<KspkgEntry> FileEntries => _entries.Where(static entry => !entry.IsDirectory);

    private KspkgArchive(string filePath, FileStream stream, KspkgEntry[] entries, KspkgEntry[] sortedById)
    {
        FilePath = filePath;
        ArchiveLength = stream.Length;
        _stream = stream;
        _entries = entries;
        _sortedById = sortedById;
    }

    public static KspkgArchive Open(string packagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        var fullPath = Path.GetFullPath(packagePath);
        var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 1,
            FileOptions.RandomAccess);

        try
        {
            var fileLength = stream.Length;
            if (fileLength < TableSize)
            {
                throw new InvalidDataException(
                    $"L’archive '{fullPath}' ({fileLength} octets) est plus petite que la table d’index de 64 Mio.");
            }

            var table = new byte[TableSize];
            ReadExactAt(stream.SafeFileHandle, table, fileLength - TableSize);
            XorBuffer(table);

            var entries = new List<KspkgEntry>(4096);
            var isSorted = true;
            ulong previousId = 0;

            for (var bucketOffset = 0; bucketOffset < TableSize; bucketOffset += BucketSize)
            {
                var bucket = table.AsSpan(bucketOffset, BucketSize);
                if (bucket[0] == 0) continue;

                var pathField = bucket[..228];
                var zeroIndex = pathField.IndexOf((byte)0);
                var pathByteLen = zeroIndex < 0 ? 228 : zeroIndex;
                if (pathByteLen == 0) continue;

                var kind = BinaryPrimitives.ReadUInt16LittleEndian(bucket.Slice(228, 2));
                var entryId = BinaryPrimitives.ReadUInt64LittleEndian(bucket.Slice(232, 8));
                var size = BinaryPrimitives.ReadUInt32LittleEndian(bucket.Slice(240, 4));
                var dataOffset = BinaryPrimitives.ReadUInt64LittleEndian(bucket.Slice(248, 8));
                var entryPath = Encoding.UTF8.GetString(pathField[..pathByteLen]);

                if (kind != (ushort)KspkgEntryKind.Directory)
                {
                    var maxDataEnd = (ulong)(fileLength - TableSize);
                    if (dataOffset > maxDataEnd || size > maxDataEnd - dataOffset)
                    {
                        throw new InvalidDataException(
                            $"L’entrée '{entryPath}' dépasse la zone de données de '{fullPath}' (offset={dataOffset}, taille={size}).");
                    }
                }

                if (entries.Count > 0 && entryId < previousId)
                    isSorted = false;

                previousId = entryId;
                entries.Add(new KspkgEntry(entryPath, dataOffset, size, kind, entryId));
            }

            var entriesArray = entries.ToArray();
            KspkgEntry[] sortedArray;
            if (isSorted)
            {
                sortedArray = entriesArray;
            }
            else
            {
                sortedArray = (KspkgEntry[])entriesArray.Clone();
                Array.Sort(sortedArray, static (left, right) => left.EntryId.CompareTo(right.EntryId));
            }

            return new KspkgArchive(fullPath, stream, entriesArray, sortedArray);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Computes the Kunos engine 64-bit FNV-1a hash over the UTF-16LE bytes of the lower-cased path.
    /// </summary>
    public static ulong ComputeEntryId(ReadOnlySpan<char> path)
    {
        Span<char> scratch = path.Length <= 256 ? stackalloc char[path.Length] : new char[path.Length];
        var written = path.ToLowerInvariant(scratch);
        var lower = written == path.Length ? scratch : path.ToString().ToLowerInvariant().AsSpan();

        var hash = FnvOffsetBasis;
        foreach (var ch in lower)
        {
            hash = (hash ^ (byte)(ch & 0xFF)) * FnvPrime;
            hash = (hash ^ (byte)(ch >> 8)) * FnvPrime;
        }
        return hash;
    }

    /// <summary>
    /// XORs <paramref name="buffer"/> in-place by 64-bit words using <see cref="EngineKey"/> at byte <paramref name="phase"/>.
    /// </summary>
    public static void XorBuffer(Span<byte> buffer, int phase = 0)
    {
        if (buffer.IsEmpty) return;

        phase &= 7;
        var keyWord = phase == 0 ? EngineKeyWord : BitOperations.RotateRight(EngineKeyWord, phase * 8);
        var words = MemoryMarshal.Cast<byte, ulong>(buffer);
        for (var i = 0; i < words.Length; i++)
            words[i] ^= keyWord;

        var key = EngineKey;
        for (var i = words.Length * 8; i < buffer.Length; i++)
            buffer[i] ^= key[(phase + i) & 7];
    }

    public static string NormalizeArchivePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path.Contains('/') ? path.Replace('/', '\\') : path;
    }

    /// <summary>
    /// Finds an entry by path using binary search on the table sorted by <see cref="KspkgEntry.EntryId"/>.
    /// </summary>
    public bool TryGetEntry(string path, out KspkgEntry entry)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(path))
        {
            entry = default;
            return false;
        }

        var normalized = NormalizeArchivePath(path);
        var targetId = ComputeEntryId(normalized);

        var lo = 0;
        var hi = _sortedById.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_sortedById[mid].EntryId < targetId) lo = mid + 1;
            else hi = mid;
        }

        for (var i = lo; i < _sortedById.Length && _sortedById[i].EntryId == targetId; i++)
        {
            if (string.Equals(_sortedById[i].Path, normalized, StringComparison.OrdinalIgnoreCase))
            {
                entry = _sortedById[i];
                return true;
            }
        }

        entry = default;
        return false;
    }

    public KspkgEntry? FindEntry(string path) =>
        TryGetEntry(path, out var entry) ? entry : null;

    /// <summary>
    /// Opens a random-access, read-only stream over the entry payload, decrypting on the fly when <c>Kind != 0</c>.
    /// </summary>
    public Stream OpenEntry(string path)
    {
        if (!TryGetEntry(path, out var entry))
            throw new FileNotFoundException($"Entrée '{path}' introuvable dans '{FilePath}'.", path);

        return OpenEntry(entry);
    }

    /// <summary>
    /// Opens a random-access, read-only stream over <paramref name="entry"/>, decrypting on the fly when <c>Kind != 0</c>.
    /// </summary>
    public Stream OpenEntry(KspkgEntry entry)
    {
        ThrowIfDisposed();
        if (entry.IsDirectory)
            throw new InvalidOperationException($"L’entrée '{entry.Path}' est un dossier (kind=1) et ne possède pas de flux.");

        return new KspkgEntryStream(this, _stream.SafeFileHandle, (long)entry.Offset, entry.Size, decrypt: !entry.IsPlain);
    }

    public byte[] ReadEntryBytes(string path)
    {
        if (!TryGetEntry(path, out var entry))
            throw new FileNotFoundException($"Entrée '{path}' introuvable dans '{FilePath}'.", path);

        return ReadEntryBytes(entry);
    }

    public byte[] ReadEntryBytes(KspkgEntry entry)
    {
        ThrowIfDisposed();
        if (entry.IsDirectory)
            throw new InvalidOperationException($"L’entrée '{entry.Path}' est un dossier (kind=1) et ne possède pas de contenu.");

        if (entry.Size == 0) return [];

        var data = new byte[entry.Size];
        ReadExactAt(_stream.SafeFileHandle, data, (long)entry.Offset);
        if (!entry.IsPlain)
            XorBuffer(data);

        return data;
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal static void ReadExactAt(SafeFileHandle handle, Span<byte> destination, long fileOffset)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[totalRead..], fileOffset + totalRead);
            if (read == 0)
                throw new EndOfStreamException($"Fin de fichier inattendue dans l’archive .kspkg à l’offset {fileOffset + totalRead}.");
            totalRead += read;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }

    private sealed class KspkgEntryStream(
        KspkgArchive owner,
        SafeFileHandle handle,
        long baseOffset,
        long length,
        bool decrypt) : Stream
    {
        private long _position;
        private bool _closed;

        public override bool CanRead => !_closed;
        public override bool CanSeek => !_closed;
        public override bool CanWrite => false;
        public override long Length
        {
            get
            {
                EnsureOpen();
                return length;
            }
        }

        public override long Position
        {
            get
            {
                EnsureOpen();
                return _position;
            }
            set
            {
                EnsureOpen();
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            EnsureOpen();
            if (buffer.IsEmpty || _position >= length) return 0;

            var toRead = (int)Math.Min(buffer.Length, length - _position);
            var slice = buffer[..toRead];
            var read = RandomAccess.Read(handle, slice, baseOffset + _position);
            if (read > 0 && decrypt)
                XorBuffer(slice[..read], phase: (int)(_position & 7));

            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int ReadByte()
        {
            Span<byte> single = stackalloc byte[1];
            return Read(single) == 1 ? single[0] : -1;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            EnsureOpen();
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            ArgumentOutOfRangeException.ThrowIfNegative(target);
            _position = target;
            return _position;
        }

        public override void Flush() => EnsureOpen();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _closed = true;
            base.Dispose(disposing);
        }

        private void EnsureOpen()
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            owner.ThrowIfDisposed();
        }
    }
}

/// <summary>
/// Builds a valid Assetto Corsa EVO <c>.kspkg</c> package from in-memory payloads and/or disk files:
/// <list type="bullet">
///   <item>Stores <c>.texturemips</c> in plaintext (<c>kind = 0</c>) and XOR-encrypts all other files at phase 0 (<c>kind = 0x100</c>).</item>
///   <item>Synthesises all parent directory entries (<c>kind = 1</c>) automatically.</item>
///   <item>Sorts the 64 MiB trailing bucket table by ascending 64-bit FNV-1a <c>entry_id</c> for Kunos binary search.</item>
///   <item>Writes atomically via a <c>.part</c> temporary file renamed on completion.</item>
/// </list>
/// </summary>
public sealed class KspkgWriter
{
    private const int IoBufferBytes = 1024 * 1024; // 1 MiB streaming buffer

    private sealed record PendingEntry(
        string ArchivePath,
        ulong EntryId,
        ReadOnlyMemory<byte>? MemoryData,
        string? SourceFilePath);

    private readonly List<PendingEntry> _entries = [];
    private readonly Dictionary<ulong, string> _seenIds = [];

    public int FileCount => _entries.Count;

    public void AddEntry(string archivePath, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        AddEntry(archivePath, data.AsMemory());
    }

    public void AddEntry(string archivePath, ReadOnlyMemory<byte> data)
    {
        var normalized = ValidateAndRegisterPath(archivePath);
        _entries.Add(new PendingEntry(normalized.Path, normalized.EntryId, data, null));
    }

    public void AddFile(string archivePath, string sourceFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        var fullSource = Path.GetFullPath(sourceFilePath);
        if (!File.Exists(fullSource))
            throw new FileNotFoundException($"Fichier source introuvable pour l’archive .kspkg : '{fullSource}'.", fullSource);

        var normalized = ValidateAndRegisterPath(archivePath);
        _entries.Add(new PendingEntry(normalized.Path, normalized.EntryId, null, fullSource));
    }

    public void WriteTo(string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var fullOutput = Path.GetFullPath(outputPath);
        var outputDir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outputDir))
            Directory.CreateDirectory(outputDir);

        // Collect all unique parent directories (kind = 1)
        var directories = new Dictionary<ulong, string>();
        foreach (var entry in _entries)
        {
            var span = entry.ArchivePath.AsSpan();
            while (true)
            {
                var sep = span.LastIndexOf('\\');
                if (sep <= 0) break;
                span = span[..sep];
                var dirPath = span.ToString();
                var dirId = KspkgArchive.ComputeEntryId(dirPath);
                if (_seenIds.TryGetValue(dirId, out var collidingFile))
                {
                    throw new InvalidOperationException(
                        $"Conflit entre le fichier '{collidingFile}' et le dossier parent '{dirPath}' dans le package.");
                }
                directories.TryAdd(dirId, dirPath);
            }
        }

        var totalRecords = _entries.Count + directories.Count;
        if (totalRecords > KspkgArchive.MaxBuckets)
        {
            throw new InvalidOperationException(
                $"Trop d’entrées ({totalRecords}) pour un seul package .kspkg (maximum {KspkgArchive.MaxBuckets}).");
        }

        var tempPath = fullOutput + ".part";
        var records = new List<(ulong EntryId, byte[] Bucket)>(totalRecords);
        var chunkBuffer = ArrayPool<byte>.Shared.Rent(IoBufferBytes);

        try
        {
            using (var output = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: IoBufferBytes))
            {
                ulong currentOffset = 0;

                foreach (var entry in _entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var isPlain = entry.ArchivePath.EndsWith(".texturemips", StringComparison.OrdinalIgnoreCase);
                    var kind = isPlain ? (ushort)KspkgEntryKind.Plain : (ushort)KspkgEntryKind.Encrypted;
                    long entryLength;

                    if (entry.MemoryData is { } memory)
                    {
                        entryLength = memory.Length;
                        if (entryLength > uint.MaxValue)
                            throw new InvalidDataException($"L’entrée '{entry.ArchivePath}' dépasse 4 Gio.");

                        if (isPlain)
                        {
                            output.Write(memory.Span);
                        }
                        else
                        {
                            WriteEncryptedSpan(output, memory.Span, chunkBuffer);
                        }
                    }
                    else
                    {
                        using var input = new FileStream(
                            entry.SourceFilePath!,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            bufferSize: IoBufferBytes,
                            FileOptions.SequentialScan);

                        entryLength = input.Length;
                        if (entryLength > uint.MaxValue)
                            throw new InvalidDataException($"L’entrée '{entry.ArchivePath}' dépasse 4 Gio.");

                        WriteFromStream(input, output, chunkBuffer, encrypt: !isPlain, cancellationToken);
                    }

                    records.Add((entry.EntryId, BuildBucket(entry.ArchivePath, kind, (uint)entryLength, currentOffset, entry.EntryId)));
                    currentOffset += (ulong)entryLength;
                }

                foreach (var (dirId, dirPath) in directories)
                {
                    records.Add((dirId, BuildBucket(dirPath, (ushort)KspkgEntryKind.Directory, 0, 0, dirId)));
                }

                records.Sort(static (left, right) => left.EntryId.CompareTo(right.EntryId));

                var table = new byte[KspkgArchive.TableSize];
                for (var i = 0; i < records.Count; i++)
                {
                    records[i].Bucket.CopyTo(table, i * KspkgArchive.BucketSize);
                }

                // Every 256-byte bucket restarts the 8-byte key at phase 0 (256 % 8 == 0),
                // so a single XOR pass encrypts all active buckets and turns unused ones into encrypted zeros.
                KspkgArchive.XorBuffer(table);
                output.Write(table);
                output.Flush();
            }

            File.Move(tempPath, fullOutput, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuffer);
        }
    }

    private (string Path, ulong EntryId) ValidateAndRegisterPath(string archivePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        var normalized = KspkgArchive.NormalizeArchivePath(archivePath.Trim());
        if (normalized.StartsWith('\\') || normalized.EndsWith('\\') || normalized.Contains(@"\\", StringComparison.Ordinal))
            throw new ArgumentException($"Chemin d’archive .kspkg invalide : '{archivePath}'.", nameof(archivePath));

        var byteCount = Encoding.UTF8.GetByteCount(normalized);
        if (byteCount > KspkgArchive.MaxPathByteLength)
        {
            throw new ArgumentException(
                $"Chemin trop long pour un enregistrement .kspkg ({byteCount} > {KspkgArchive.MaxPathByteLength} octets) : '{normalized}'.",
                nameof(archivePath));
        }

        var entryId = KspkgArchive.ComputeEntryId(normalized);
        if (_seenIds.TryGetValue(entryId, out var existing))
        {
            throw new InvalidOperationException(
                $"Deux fichiers diffèrent uniquement par la casse (ou entrent en collision FNV-1a) : '{existing}' et '{normalized}'.");
        }

        _seenIds.Add(entryId, normalized);
        return (normalized, entryId);
    }

    private static byte[] BuildBucket(string path, ushort kind, uint size, ulong offset, ulong entryId)
    {
        var bucket = new byte[KspkgArchive.BucketSize];
        var rawLen = Encoding.UTF8.GetBytes(path, bucket);
        if (rawLen > KspkgArchive.MaxPathByteLength)
            throw new InvalidDataException($"Chemin trop long pour un bucket .kspkg : '{path}'.");

        var runeCount = 0;
        foreach (var _ in path.EnumerateRunes()) runeCount++;

        BinaryPrimitives.WriteUInt16LittleEndian(bucket.AsSpan(228, 2), kind);
        BinaryPrimitives.WriteUInt16LittleEndian(bucket.AsSpan(230, 2), checked((ushort)runeCount));
        BinaryPrimitives.WriteUInt64LittleEndian(bucket.AsSpan(232, 8), entryId);
        BinaryPrimitives.WriteUInt32LittleEndian(bucket.AsSpan(240, 4), size);
        BinaryPrimitives.WriteUInt64LittleEndian(bucket.AsSpan(248, 8), offset);
        return bucket;
    }

    private static void WriteEncryptedSpan(Stream output, ReadOnlySpan<byte> source, byte[] scratch)
    {
        var offset = 0;
        while (offset < source.Length)
        {
            var count = Math.Min(scratch.Length, source.Length - offset);
            var slice = scratch.AsSpan(0, count);
            source.Slice(offset, count).CopyTo(slice);
            KspkgArchive.XorBuffer(slice, phase: offset & 7);
            output.Write(slice);
            offset += count;
        }
    }

    private static void WriteFromStream(
        Stream input,
        Stream output,
        byte[] scratch,
        bool encrypt,
        CancellationToken cancellationToken)
    {
        var phase = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(scratch, 0, scratch.Length);
            if (read <= 0) break;

            var slice = scratch.AsSpan(0, read);
            if (encrypt)
            {
                KspkgArchive.XorBuffer(slice, phase);
                phase = (phase + read) & 7;
            }
            output.Write(slice);
        }
    }
}
