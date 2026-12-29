using System.Buffers.Binary;
using System.Reflection;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Writer;

namespace Packwright.SmokeTests;

/// <summary>
/// Editing must keep what the original tool wrote. For every package given, writes the end of the package again without
/// changing anything and compares it with the original byte for byte, and encrypts the protected entries again. Then adds
/// a few bytes to param.json, which moves every entry behind it, and checks that nothing else changed. Reads the packages
/// only; nothing is written to the disk. Works on real packages from any tool, which the tests' own packages cannot replace.
/// Usage: SmokeTests keep-original &lt;package or folder&gt;...
/// </summary>
internal static class KeepOriginalTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly string Passcode = new('0', 32);

    public static int Run(string[] paths)
    {
        string[] files = paths.SelectMany(path => Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.pkg", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true })
            : [path]).ToArray();
        int same = 0, skipped = 0, failed = 0;
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            string? problem;
            try { problem = Check(files[i]); }
            catch (Exception ex) { problem = (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message; }
            if (problem is null) Interlocked.Increment(ref same);
            else if (problem.Length == 0) Interlocked.Increment(ref skipped);
            else { Interlocked.Increment(ref failed); Console.WriteLine($"  FAIL package {i + 1}: {problem}"); }
        });
        Console.WriteLine($"{same} kept their original, {skipped} cannot be edited (retail, patch or metadata only), {failed} FAILED");
        Console.WriteLine($"{_manifests} have a manifest, and it was right before and after an edit");
        return failed == 0 && same > 0 ? 0 : 1;
    }

    private static string? Check(string path)
    {
        PkgPackage package;
        try { package = PkgPackage.Open(path, Passcode); }
        catch (InvalidDataException) { return string.Empty; }
        using (package)
        {
            if (package.IsMetadataOnly || package.IsRetail || package.IsPatchImage) return string.Empty;
            byte[] original = new byte[package.FileSize - package.CntOffset];
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                file.Position = package.CntOffset;
                file.ReadExactly(original);
            }
            byte[] again = Tail(package, new Dictionary<uint, byte[]>());
            if (!again.AsSpan().SequenceEqual(original))
                return $"writing it again without a change differs at 0x{again.AsSpan().CommonPrefixLength(original):X} (lengths {again.Length:N0} and {original.Length:N0})";

            // Protected entries: encrypting what was read must give the stored bytes.
            int table = BitConverter.ToInt32([original[0x1B], original[0x1A], original[0x19], original[0x18]]);
            MethodInfo protect = typeof(CntBuilder).GetMethods(Hidden).First(m => m.Name == "Protect" && m.GetParameters()[1].ParameterType == typeof(ReadOnlySpan<byte>));
            var encrypt = protect.CreateDelegate<Encrypt>();
            for (int i = 0; i < package.Entries.Count; i++)
            {
                PkgEntry entry = package.Entries[i];
                if (!entry.IsEncrypted) continue;
                byte[] made = encrypt(package.ReadEntry(entry, Passcode), original.AsSpan(table + i * 32, 32), package.ContentId, Passcode);
                if (!made.AsSpan().SequenceEqual(original.AsSpan((int)entry.Offset, made.Length))) return $"entry 0x{entry.Id:X4} encrypts differently";
            }
            byte[] param = [.. package.ReadEntry(package.Entries.First(e => e.Id == PkgEntryTable.ParamJson)), .. new byte[100].Select(_ => (byte)' ')];
            byte[] moved = Tail(package, new Dictionary<uint, byte[]> { [PkgEntryTable.ParamJson] = param });
            foreach (int at in new[] { 0x04, 0x08, 0x70, 0x74, 0x78, 0x80, 0x84, 0x9C })
                if (!moved.AsSpan(at, 4).SequenceEqual(original.AsSpan(at, 4))) return $"header field 0x{at:X} changed";

            // The manifest some packages have: right before the edit, and right after it for what it says now.
            foreach ((string when, byte[] tail) in new[] { ("before", original), ("after", moved) })
            {
                int end = (int)(BinaryPrimitives.ReadUInt64BigEndian(tail.AsSpan(0x20)) + BinaryPrimitives.ReadUInt64BigEndian(tail.AsSpan(0x28)));
                if (end == tail.Length || InstallArchive.Read(tail[end..], InstallManifest.FileName) is not { } manifest) break;
                IReadOnlyList<string> wrong = InstallManifest.Wrong(manifest, InstallManifest.Read(tail[..end], package.CntOffset));
                if (wrong.Count > 0) return $"the manifest does not describe the package {when} the edit: {string.Join(", ", wrong)}";
                if (when == "after") Interlocked.Increment(ref _manifests);
            }
            return null;
        }
    }

    private static int _manifests;

    private delegate byte[] Encrypt(byte[] plain, ReadOnlySpan<byte> row, string contentId, string passcode);

    private static byte[] Tail(PkgPackage package, Dictionary<uint, byte[]> replacements)
    {
        Type type = typeof(PkgRepackager);
        object rewrite = type.GetMethod("Prepare", Hidden)!.Invoke(null, [package, replacements, Passcode])!;
        object header = rewrite.GetType().GetProperty("Header")!.GetValue(rewrite)!;
        bool hasArchive = ((byte[])rewrite.GetType().GetProperty("Archive")!.GetValue(rewrite)!).Length > 0;
        object? checksums = !hasArchive ? Array.Empty<byte>() : type.GetMethod("StoredChecksums", Hidden)!.Invoke(null, [package, header]);
        if (checksums is null) throw new InvalidDataException("the package's own checksum table does not match it");
        var memory = new MemoryStream();
        type.GetMethod("WriteTail", Hidden)!.Invoke(null, [memory, 0L, package, rewrite, checksums, PkgKeySet.None, Passcode, CancellationToken.None]);
        return memory.ToArray();
    }
}
