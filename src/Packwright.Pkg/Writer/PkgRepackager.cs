// Packwright.Pkg - rewrites the metadata of a finished package without touching its inner image.
//
// Editing a title's details (name, version, artwork, music, DRM and so on) only changes entries of the metadata
// container. The outer image, with the inner image inside it, stays byte for byte as it is, so the edit costs one pass
// over the file instead of a rebuild. The container and the install metadata archive are changed where they have to be and
// otherwise kept as the original tool wrote them (see CntPatcher and InstallArchive), with every digest brought up to date.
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
    /// <summary>What is needed to write the end of the package again.</summary>
    private sealed class Rewrite
    {
        public required IReadOnlyDictionary<uint, byte[]> Replacements { get; init; }
        /// <summary>The first block of the package, as it was and as it has to be.</summary>
        public required byte[] OldHeader { get; init; }
        public required byte[] Header { get; init; }
        public required byte[] Container { get; init; }
        /// <summary>The install metadata archive. Empty when the package ends with its container, as some do; none is added then.</summary>
        public required byte[] Archive { get; init; }
        /// <summary>The new DRM flag, or null when it does not change.</summary>
        public bool? Upgradable { get; init; }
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

        // ---- what really changes ----------------------------------------------------------------------------------------
        PkgEntry paramEntry = source.Entries.FirstOrDefault(e => e.Id == PkgEntryTable.ParamJson)
            ?? throw new InvalidDataException("The package has no param.json.");
        byte[] ReadStored(PkgEntry e) => e.IsEncrypted ? source.ReadEntry(e, passcode) : source.ReadEntry(e);
        var changes = new Dictionary<uint, byte[]>();
        foreach (var (id, bytes) in replacements)
        {
            if (id is PkgEntryTable.ImageDigests || PkgEntryTable.IsSystem(id)) throw new ArgumentException($"Entry 0x{id:X4} cannot be replaced.", nameof(replacements));
            PkgEntry? existing = source.Entries.FirstOrDefault(e => e.Id == id);
            if (existing is null || !ReadStored(existing).AsSpan().SequenceEqual(bytes)) changes[id] = bytes;
        }

        // ---- the parts of the source that are kept -----------------------------------------------------------------------
        byte[] fih = new byte[FinalImage.HeaderSize], container, archive;
        using (FileStream read = OpenShared(source.Path))
        {
            read.ReadExactly(fih);
            byte[] Segment(string name)
            {
                (string _, long offset, long size) = source.Segments.First(segment => segment.Name == name);
                if (size > Array.MaxLength) throw new NotSupportedException("The metadata at the end of this package is too large to be edited.");
                byte[] bytes = new byte[size];
                read.Position = offset;
                read.ReadExactly(bytes);
                return bytes;
            }
            container = Segment("SC");
            archive = Segment("SI");
        }

        // ---- fields that follow the parameter file ------------------------------------------------------------------------
        byte[] header = fih;
        bool? upgradable = null;
        if (changes.TryGetValue(PkgEntryTable.ParamJson, out byte[]? param))
        {
            (string? oldVersion, bool oldUpgradable) = PkgBuilder.ReadParam(source.ReadEntry(paramEntry));
            (string? newVersion, bool newUpgradable) = PkgBuilder.ReadParam(param);
            uint version = FinalImage.ContentVersionBcd(newVersion);
            if (version != 0 && newVersion != oldVersion)
            {
                header = (byte[])fih.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x9C), version);
            }
            if (newUpgradable != oldUpgradable) upgradable = newUpgradable;
        }
        return new Rewrite
        {
            Replacements = changes, OldHeader = fih, Header = header, Container = container, Archive = archive, Upgradable = upgradable,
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

    /// <summary>Writes the metadata container and, when the package has one, the install metadata archive at <paramref name="start"/>, and ends the stream there.</summary>
    private static int WriteTail(Stream output, long start, PkgPackage source, Rewrite rewrite, byte[] outerChecksums, PkgKeySet keys,
        string passcode, CancellationToken cancellationToken)
    {
        byte[] container = CntPatcher.Patch(source, rewrite.Container, rewrite.Replacements, rewrite.OldHeader, rewrite.Header, rewrite.Upgradable,
            keys, passcode, cancellationToken);
        output.Position = start;
        output.Write(container);
        int entryCount = (int)BinaryPrimitives.ReadUInt32BigEndian(container.AsSpan(0x10));
        if (rewrite.Archive.Length == 0)
        {
            output.SetLength(start + container.Length);
            return entryCount;
        }

        byte[] checksums = new byte[outerChecksums.Length + container.Length / OuterPfsWriter.BlockSize * 4];
        outerChecksums.CopyTo(checksums, 0);
        for (int at = 0, line = outerChecksums.Length; at < container.Length; at += OuterPfsWriter.BlockSize, line += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(checksums.AsSpan(line), Crc32C.Compute(container.AsSpan(at, OuterPfsWriter.BlockSize)));

        var members = new Dictionary<string, byte[]> { ["playgo-chunk.crc"] = checksums };
        if (rewrite.Replacements.TryGetValue(PkgEntryTable.PlayGoChunk, out byte[]? playGo)) members["playgo-chunk.dat"] = playGo;
        if (rewrite.Replacements.TryGetValue(0x3000, out byte[]? scenario)) members["playgo-scenario.json"] = scenario;
        if (InstallArchive.Read(rewrite.Archive, InstallManifest.FileName) is { } manifest)
            members[InstallManifest.FileName] = InstallManifest.Update(manifest, InstallManifest.Read(rewrite.Container, source.CntOffset),
                InstallManifest.Read(container, source.CntOffset));
        byte[] archive = InstallArchive.Replace(rewrite.Archive, members);
        output.Write(archive);
        output.SetLength(start + container.Length + archive.Length);
        return entryCount;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
