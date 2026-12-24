// Packwright.Pkg - rewrites the metadata of a finished package without touching its inner image.
//
// Editing a title's details (name, version, artwork, music, DRM and so on) only changes entries of the metadata
// container. The outer image, with the inner image inside it, stays byte for byte as it is, so the edit costs one pass
// over the file instead of a rebuild. The container, the finalised-image header and the install metadata archive are
// written again so that every digest and seal matches the new content.
//
// Everything that changes sits in the header block and after the outer image, so the edit can also be made inside the
// file itself. See PkgRepackager.InPlace.cs for that.
//
// This works while the content id and the passcode stay the same: the outer image is encrypted with a key derived from
// them. A change of content id needs a full rebuild.
#nullable enable
using System.Buffers.Binary;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Util;

namespace Packwright.Pkg.Writer;

public static partial class PkgRepackager
{
    /// <summary>What is needed to write the end of the package again: the new entries and what describes the outer image.</summary>
    private sealed class Rewrite
    {
        public required List<CntEntry> Entries { get; init; }
        public required byte[] Header { get; init; }
        public required byte[] Superblock { get; init; }
        public required bool Upgradable { get; init; }
        public byte[]? EntryKeys { get; init; }
        public byte[]? ImageKey { get; init; }
    }

    /// <summary>
    /// Writes a copy of <paramref name="source"/> in which the given metadata entries are replaced. Entries not named keep
    /// their content. <paramref name="replacements"/> maps entry ids (for example 0x2000 for param.json) to the new bytes.
    /// </summary>
    public static PkgBuildResult ReplaceEntries(PkgPackage source, string outputPath, IReadOnlyDictionary<uint, byte[]> replacements,
        PkgKeySet keys, string passcode, Action<string>? log = null, IProgress<PkgBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Rewrite rewrite = Prepare(source, replacements, passcode);
        long pfsSize = source.PfsSize;
        string partial = outputPath + ".packwright-part";
        try
        {
            using var output = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20);
            output.SetLength(FinalImage.HeaderSize);

            // ---- the outer image, copied as it is -------------------------------------------------------------------------
            output.Position = FinalImage.HeaderSize;
            byte[] checksums = OuterChecksums(source, rewrite.Header, output, progress, cancellationToken);

            // ---- container, header, archive -----------------------------------------------------------------------------
            progress?.Report(new PkgBuildProgress("CNT", 0, 0));
            long cntStart = FinalImage.HeaderSize + pfsSize;
            int entryCount = WriteTail(output, cntStart, source, rewrite, checksums, keys, passcode, cancellationToken);
            progress?.Report(new PkgBuildProgress("Finalize", 0, 0));
            output.Position = 0;
            output.Write(rewrite.Header, 0, rewrite.Header.Length);
            output.Flush(true);
            output.Dispose();

            if (File.Exists(outputPath)) File.Delete(outputPath);
            File.Move(partial, outputPath);
            log?.Invoke("Done.");
            return new PkgBuildResult
            {
                OutputPath = Path.GetFullPath(outputPath), PackageSize = new FileInfo(outputPath).Length,
                InnerFiles = source.Files.Count, MetadataEntries = entryCount, Warnings = [],
            };
        }
        catch
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch (IOException) { }
            throw;
        }
    }

    private static Rewrite Prepare(PkgPackage source, IReadOnlyDictionary<uint, byte[]> replacements, string passcode)
    {
        if (source.IsMetadataOnly || source.IsRetail)
            throw new NotSupportedException("Only a debug package with an inner image can be rewritten.");
        if (passcode.Length != 32) throw new ArgumentException("The passcode must be exactly 32 characters.", nameof(passcode));

        // ---- entries: everything the source has, with the replacements applied ----------------------------------------
        var system = new HashSet<uint> { 0x0001, 0x0010, 0x0020, 0x0080, 0x0100, 0x0200 };
        var entries = new List<CntEntry>();
        var seen = new HashSet<uint>();
        foreach (PkgEntry e in source.Entries)
        {
            if (system.Contains(e.Id)) continue;
            seen.Add(e.Id);
            byte[] data = replacements.TryGetValue(e.Id, out byte[]? replacement)
                ? replacement
                : e.IsEncrypted ? source.ReadEntry(e, passcode) : source.ReadEntry(e);
            entries.Add(new CntEntry
            {
                Id = e.Id, Data = data, Length = data.Length,
                NameOverride = e.Name, Flags1 = e.Flags1, Flags2 = e.Flags2,
            });
        }
        foreach (var (id, bytes) in replacements)
            if (seen.Add(id)) entries.Add(new CntEntry { Id = id, Data = bytes, Length = bytes.Length });
        byte[] param = entries.FirstOrDefault(e => e.Id == PkgEntryTable.ParamJson)?.Data
            ?? throw new InvalidDataException("The package has no param.json.");
        (string? contentVersion, bool upgradable) = PkgBuilder.ReadParam(param);

        // ---- what describes the outer image, taken from the source ------------------------------------------------------
        byte[] superblock = new byte[OuterPfsWriter.BlockSize];
        byte[] fih = new byte[FinalImage.HeaderSize];
        using (FileStream read = OpenShared(source.Path))
        {
            read.ReadExactly(fih);
            read.Position = source.SuperblockOffset;
            read.ReadExactly(superblock);
        }
        uint version = FinalImage.ContentVersionBcd(contentVersion);
        if (version != 0) BinaryPrimitives.WriteUInt32LittleEndian(fih.AsSpan(0x9C), version);

        // The wrapped keys depend only on the content id and the passcode, which stay the same, so they stay too.
        byte[]? SystemEntry(uint id) => source.Entries.FirstOrDefault(e => e.Id == id) is { IsEncrypted: false } e ? source.ReadEntry(e) : null;
        return new Rewrite
        {
            Entries = entries, Header = fih, Superblock = superblock, Upgradable = upgradable,
            EntryKeys = SystemEntry(PkgEntryTable.EntryKeys), ImageKey = SystemEntry(PkgEntryTable.ImageKey),
        };
    }

    /// <summary>
    /// The checksum of the header block and of every block of the outer image, read from the file. The blocks are also
    /// written to <paramref name="copyTo"/> when it is given.
    /// </summary>
    private static byte[] OuterChecksums(PkgPackage source, byte[] header, Stream? copyTo, IProgress<PkgBuildProgress>? progress,
        CancellationToken cancellationToken)
    {
        long blocks = source.PfsSize / OuterPfsWriter.BlockSize;
        byte[] checksums = new byte[(blocks + 1) * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(checksums, Crc32C.Compute(header));
        using var read = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        read.Position = source.PfsOffset;
        byte[] block = new byte[OuterPfsWriter.BlockSize];
        for (long i = 0; i < blocks; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            read.ReadExactly(block);
            copyTo?.Write(block, 0, block.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(checksums.AsSpan((int)(i + 1) * 4), Crc32C.Compute(block));
            if ((i & 255) == 0) progress?.Report(new PkgBuildProgress("Outer PFS", i * OuterPfsWriter.BlockSize, source.PfsSize));
        }
        progress?.Report(new PkgBuildProgress("Outer PFS", source.PfsSize, source.PfsSize));
        return checksums;
    }

    /// <summary>Writes the metadata container and the install metadata archive at <paramref name="start"/>, and ends the stream there.</summary>
    private static int WriteTail(Stream output, long start, PkgPackage source, Rewrite rewrite, byte[] outerChecksums, PkgKeySet keys,
        string passcode, CancellationToken cancellationToken)
    {
        CntResult cnt = CntBuilder.Build(output, start, new CntParameters
        {
            ContentId = source.ContentId, Passcode = passcode, Keys = keys, Entries = rewrite.Entries, PfsSize = source.PfsSize,
            ImageSeed = rewrite.Superblock.AsSpan(0x370, 16).ToArray(), SuperblockDigest = Sha3.Hash(rewrite.Superblock),
            FihDigest = Sha3.Hash(rewrite.Header), Upgradable = rewrite.Upgradable,
            KeptEntryKeys = rewrite.EntryKeys, KeptImageKey = rewrite.ImageKey,
        }, cancellationToken);

        byte[] checksums = new byte[outerChecksums.Length + cnt.Size / OuterPfsWriter.BlockSize * 4];
        outerChecksums.CopyTo(checksums, 0);
        byte[] block = new byte[OuterPfsWriter.BlockSize];
        output.Position = start;
        for (long at = 0; at < cnt.Size; at += block.Length)
        {
            output.ReadExactly(block);
            BinaryPrimitives.WriteUInt32LittleEndian(checksums.AsSpan((int)(outerChecksums.Length + at / block.Length * 4)), Crc32C.Compute(block));
        }
        byte[]? playGo = rewrite.Entries.FirstOrDefault(e => e.Id == PkgEntryTable.PlayGoChunk)?.Data;
        byte[]? scenario = rewrite.Entries.FirstOrDefault(e => e.Id == 0x3000)?.Data;
        byte[] archive = FinalImage.BuildArchive(source.ContentId, source.StoredImageSize, playGo, scenario, checksums, null);
        output.Position = start + cnt.Size;
        output.Write(archive, 0, archive.Length);
        output.SetLength(start + cnt.Size + archive.Length);
        return cnt.EntryCount;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
