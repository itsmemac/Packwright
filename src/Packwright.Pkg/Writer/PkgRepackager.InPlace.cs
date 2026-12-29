// Packwright.Pkg - edits the metadata of a package inside the file itself, for packages too big to copy.
//
// The order keeps the package recoverable at every moment:
//   1. the new end of the file is built completely in a file next to the package;
//   2. the bytes about to be overwritten are saved to "<package>.packwright-undo" and flushed to the disk;
//   3. only then is the package changed, flushed and checked;
//   4. the undo file is deleted.
// If anything fails after step 2 the old bytes are put back at once. If the program or the computer stops, the undo file
// is still there and Recover puts them back later.
#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Util;

namespace Packwright.Pkg.Writer;

public static partial class PkgRepackager
{
    private const string UndoSuffix = ".packwright-undo";
    private const string TailSuffix = ".packwright-tail";
    private static ReadOnlySpan<byte> UndoMagic => "PWUNDO01"u8;
    private const int UndoHeaderSize = 8 + 8 + 8 + 32 + 32;      // magic, length of the package, start of the saved end, SHA-256 of the saved bytes, fingerprint

    /// <summary>True when an edit of this package was cut off and its old bytes are waiting to be put back.</summary>
    public static bool NeedsRecovery(string path) => File.Exists(path + UndoSuffix);

    /// <summary>
    /// Replaces metadata entries inside <paramref name="path"/> itself. The game data is neither copied nor moved, so the
    /// free space needed is about twice the size of the package's metadata. Entries not named keep their content.
    /// </summary>
    /// <param name="onWritten">Called after the package was changed and before it is checked (used by the tests).</param>
    public static void ReplaceEntriesInPlace(string path, IReadOnlyDictionary<uint, byte[]> replacements, PkgKeySet keys, string passcode,
        IProgress<PkgBuildProgress>? progress = null, CancellationToken cancellationToken = default, Action? onWritten = null)
    {
        path = Path.GetFullPath(path);
        Recover(path);
        string tailPath = path + TailSuffix, undoPath = path + UndoSuffix;
        if (File.Exists(undoPath)) throw new IOException("Another edit of this package is still running: " + path);
        try
        {
            byte[] header;
            long tailStart;
            using (PkgPackage source = PkgPackage.Open(path, passcode))
            {
                Rewrite rewrite = Prepare(source, replacements, passcode);
                tailStart = source.CntOffset;
                if (source.PfsOffset != FinalImage.HeaderSize || tailStart != FinalImage.HeaderSize + source.PfsSize)
                    throw new NotSupportedException("The parts of this package are not in the usual order, so it cannot be edited directly. Write a new copy instead.");
                header = rewrite.Header;
                byte[] checksums = rewrite.Archive.Length == 0 ? []      // no archive, so no table that would hold them
                    : StoredChecksums(source, header) ?? OuterChecksums(source, header, null, progress, cancellationToken);
                progress?.Report(new PkgBuildProgress("CNT", 0, 0));
                using var tail = new FileStream(tailPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20);
                WriteTail(tail, 0, source, rewrite, checksums, keys, passcode, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            SaveUndo(path, tailStart, undoPath);

            // From here on the package is being changed: this part is short and is not cancelled.
            progress?.Report(new PkgBuildProgress("Finalize", 0, 0));
            using (FileStream undo = new(undoPath, FileMode.Open, FileAccess.Read, FileShare.None))   // held, so no other copy recovers it now
            try
            {
                using (var package = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1 << 20))
                using (var tail = new FileStream(tailPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                {
                    long end = tailStart + tail.Length;
                    if (end > package.Length) package.SetLength(end);       // takes the space before anything is overwritten
                    package.Position = tailStart;
                    tail.CopyTo(package, 1 << 20);
                    package.SetLength(end);
                    package.Position = 0;
                    package.Write(header);
                    package.Flush(true);
                }
                onWritten?.Invoke();
                CheckResult(path, passcode, replacements);
            }
            catch
            {
                Restore(path, undo);        // if this fails too, the undo file stays for Recover
                undo.Dispose();
                File.Delete(undoPath);
                throw;
            }
            File.Delete(undoPath);
        }
        finally
        {
            try { File.Delete(tailPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Puts back the old bytes of a package whose edit was cut off. Returns false when there is nothing to do, or when the
    /// edit is still running in another copy of the program.
    /// </summary>
    public static bool Recover(string path)
    {
        path = Path.GetFullPath(path);
        string undoPath = path + UndoSuffix;
        if (!File.Exists(undoPath) || !File.Exists(path)) return false;
        FileStream undo;
        try { undo = new FileStream(undoPath, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { return false; }
        using (undo) Restore(path, undo);
        File.Delete(undoPath);
        try { File.Delete(path + TailSuffix); } catch (IOException) { }
        return true;
    }

    private static void SaveUndo(string path, long tailStart, string undoPath)
    {
        // Written under another name first: a file called "undo" is always complete.
        string part = undoPath + "-part";
        try
        {
            using (FileStream package = OpenShared(path))
            using (var undo = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            {
                byte[] head = new byte[UndoHeaderSize];
                undo.Write(head);
                byte[] header = new byte[FinalImage.HeaderSize];
                package.ReadExactly(header);
                undo.Write(header);
                package.Position = tailStart;
                package.CopyTo(undo, 1 << 20);

                undo.Position = UndoHeaderSize;
                byte[] hash = SHA256.HashData(undo);
                UndoMagic.CopyTo(head);
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(8), package.Length);
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(16), tailStart);
                hash.CopyTo(head, 24);
                Fingerprint(package, tailStart).CopyTo(head, 56);
                undo.Position = 0;
                undo.Write(head);
                undo.Flush(true);
            }
            File.Move(part, undoPath);
        }
        finally
        {
            try { File.Delete(part); } catch (IOException) { }
        }
    }

    private static void Restore(string path, FileStream undo)
    {
        undo.Position = 0;
        byte[] head = new byte[UndoHeaderSize];
        undo.ReadExactly(head);
        long length = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(8)), tailStart = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(16));
        if (!head.AsSpan(0, 8).SequenceEqual(UndoMagic) || undo.Length != UndoHeaderSize + FinalImage.HeaderSize + (length - tailStart)
            || !SHA256.HashData(undo).AsSpan().SequenceEqual(head.AsSpan(24, 32)))
            throw new InvalidDataException("The saved data for undoing the last edit is damaged: " + undo.Name);

        undo.Position = UndoHeaderSize;
        byte[] header = new byte[FinalImage.HeaderSize];
        undo.ReadExactly(header);
        using var package = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1 << 20);
        // The file may have been replaced by another one since: its game data tells.
        if (package.Length < tailStart || !Fingerprint(package, tailStart).AsSpan().SequenceEqual(head.AsSpan(56, 32)))
            throw new InvalidDataException("This is not the package whose last edit was cut off, so it was left alone. If it is a new copy, delete " + undo.Name);
        package.Position = tailStart;
        undo.CopyTo(package, 1 << 20);
        package.SetLength(length);
        package.Position = 0;
        package.Write(header);
        package.Flush(true);
    }

    // The first and last blocks of the outer image, which an edit never changes. The first holds the image's random seed.
    private static byte[] Fingerprint(FileStream package, long tailStart)
    {
        byte[] blocks = new byte[2 * OuterPfsWriter.BlockSize];
        package.Position = FinalImage.HeaderSize;
        package.ReadExactly(blocks, 0, OuterPfsWriter.BlockSize);
        package.Position = tailStart - OuterPfsWriter.BlockSize;
        package.ReadExactly(blocks, OuterPfsWriter.BlockSize, OuterPfsWriter.BlockSize);
        return SHA256.HashData(blocks);
    }

    private static void CheckResult(string path, string passcode, IReadOnlyDictionary<uint, byte[]> replacements)
    {
        using PkgPackage package = PkgPackage.Open(path, passcode);
        foreach (var (id, bytes) in replacements)
        {
            PkgEntry? entry = package.Entries.FirstOrDefault(e => e.Id == id);
            byte[]? stored = entry is null ? null : entry.IsEncrypted ? package.ReadEntry(entry, passcode) : package.ReadEntry(entry);
            if (stored is null || !stored.AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"Entry 0x{id:X4} did not read back as it was written. The package was put back as it was.");
        }
        PkgCheck? failed = PkgValidator.Validate(package, decodeContent: false).Failures
            .FirstOrDefault(check => check.Name is "Header" or "Metadata entries" or "Metadata digests");
        if (failed is not null)
            throw new InvalidDataException($"The edited package did not pass its check ({failed.Detail}). The package was put back as it was.");
    }

    /// <summary>
    /// The checksums of the outer image from the table the package carries, with the header's one replaced. Null when there
    /// is no usable table or a sample of it does not match the file; the checksums are then worked out from the image.
    /// </summary>
    private static byte[]? StoredChecksums(PkgPackage source, byte[] newHeader)
    {
        long blocks = source.PfsSize / OuterPfsWriter.BlockSize;
        (string _, long offset, long size) = source.Segments.First(segment => segment.Name == "SI");
        if (size <= 0 || size > int.MaxValue / 2) return null;
        using FileStream file = OpenShared(source.Path);
        byte[] table;
        try
        {
            byte[] archive = new byte[size];
            file.Position = offset;
            file.ReadExactly(archive);
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            ZipArchiveEntry? member = zip.Entries.FirstOrDefault(e => e.Name == "playgo-chunk.crc");
            if (member is null || member.Length < (blocks + 1) * 4) return null;
            table = new byte[(blocks + 1) * 4];
            using Stream stream = member.Open();
            stream.ReadExactly(table);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or NotSupportedException) { return null; }

        byte[] block = new byte[OuterPfsWriter.BlockSize];
        const int samples = 64;
        IEnumerable<long> picked = Enumerable.Range(0, samples).Select(i => i * Math.Max(1, blocks / samples)).Where(i => i < blocks)
            .Append(blocks - 1).Append((source.SuperblockOffset - source.PfsOffset) / OuterPfsWriter.BlockSize).Select(i => i + 1).Prepend(0).Distinct();
        foreach (long index in picked)
        {
            file.Position = index * OuterPfsWriter.BlockSize;
            file.ReadExactly(block);
            if (Crc32C.Compute(block) != BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan((int)index * 4))) return null;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(table, Crc32C.Compute(newHeader));
        return table;
    }
}
