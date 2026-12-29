using System.Security.Cryptography;
using Packwright.App.Services;
using Packwright.Containers;
using Packwright.Core.Builders;
using Packwright.Core.Services;
using Packwright.Core.Tasks;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Writer;

namespace Packwright.SmokeTests;

/// <summary>
/// Replacing the icon, the background pictures and the music of a title in every format, and of a package both in a copy
/// and directly inside the file. The direct edit is also cut off at its worst moment to check that the old package comes
/// back. Builds a small made-up title of its own.
/// Usage: SmokeTests artwork-edit &lt;work folder&gt; [with|without]  (one of the two titles only, to run them side by side)
/// </summary>
internal static class ArtworkEditTests
{
    private const string Passcode = "00000000000000000000000000000000";
    private const string ContentId = "UP9999-PPSA99101_00-STARLIGHTCOURIER";
    private static readonly string[] Names = ["icon0.png", "icon0.dds", "pic0.png", "pic0.dds", "pic1.png", "pic1.dds", "snd0.at9"];
    private static int _failures;

    public static async Task<int> Run(string[] args)
    {
        string work = Path.GetFullPath(args[1]);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        try
        {
            TemporaryFolders.Configure(Path.Combine(work, "temp"), nextToOutput: false);
            string full = MakeDump(Path.Combine(work, "full"), artwork: true), bare = MakeDump(Path.Combine(work, "bare"), artwork: false);

            // The new files: an icon, a tall and a wide picture that must be fitted, and music.
            string files = Path.Combine(work, "new");
            Directory.CreateDirectory(files);
            string icon = Path.Combine(files, "icon.png"), tall = Path.Combine(files, "tall.png"), wide = Path.Combine(files, "wide.png"),
                music = Path.Combine(files, "theme.at9");
            File.WriteAllBytes(icon, Picture(512, 512, 40));
            File.WriteAllBytes(tall, Picture(600, 900, 90));
            File.WriteAllBytes(wide, Picture(1920, 1080, 140));
            File.WriteAllBytes(music, Music(300_000, 9));
            MetadataEdit Edit(bool direct = false) => new()
            {
                IconPath = icon, Background0Path = tall, Background1Path = wide, MusicPath = music, Direct = direct
            };
            var expected = new Dictionary<string, byte[]>
            {
                ["icon0.png"] = Ps5TitleMedia.IconPng(File.ReadAllBytes(icon)), ["pic0.png"] = Ps5TitleMedia.BackgroundPng(File.ReadAllBytes(tall)),
                ["pic1.png"] = Ps5TitleMedia.BackgroundPng(File.ReadAllBytes(wide)), ["snd0.at9"] = File.ReadAllBytes(music)
            };
            foreach (string name in new[] { "icon0", "pic0", "pic1" }) expected[name + ".dds"] = Ps5DdsEncoder.EncodePng(expected[name + ".png"]);

            Console.WriteLine("== preparing pictures and music");
            (_, int width, int height) = Ps5ImageCodec.DecodeToRgba(expected["pic0.png"]);
            Check("a tall picture becomes 3840x2160", (width, height) == (3840, 2160));
            Check("a picture of the right size is kept as it is", ReferenceEquals(expected["pic0.png"], Ps5TitleMedia.BackgroundPng(expected["pic0.png"])));
            Check("pictures are 24-bit without transparency, as in real titles",
                expected["pic0.png"][25] == 2 && expected["pic1.png"][25] == 2 && expected["icon0.png"][25] == 2);
            Check("ATRAC9 music is accepted", Ps5TitleMedia.IsAtrac9(expected["snd0.at9"]));
            byte[] pcm = Music(1000, 1);
            pcm[45] ^= 0xFF;
            Check("other WAVE files are not", !Ps5TitleMedia.IsAtrac9(pcm));
            Check("a cut-off header is not", !Ps5TitleMedia.IsAtrac9(expected["snd0.at9"].AsSpan(0, 30)));

            foreach ((string label, string dump, bool textures) in new[] { ("title with artwork", full, true), ("title without artwork", bare, false) })
            {
                if (args.Length > 2 && args[2] != (textures ? "with" : "without")) continue;
                string images = Path.Combine(work, textures ? "with" : "without");
                Directory.CreateDirectory(images);
                Console.WriteLine($"\n== {label}: folder and images");
                string exfat = Path.Combine(images, "game.exfat"), ffpkg = Path.Combine(images, "game.ffpkg"), pfs = Path.Combine(images, "game.ffpfsc"),
                    zar = Path.Combine(images, "game.zar");
                await Ps5ImageConversionService.ConvertAsync(dump, exfat, Ps5ImageConversionTarget.Exfat);
                await Ps5ImageConversionService.ConvertAsync(dump, ffpkg, Ps5ImageConversionTarget.Ffpkg);
                await Ps5ImageConversionService.ConvertAsync(exfat, pfs, Ps5ImageConversionTarget.Ffpfsc);
                await Ps5ImageConversionService.ConvertAsync(dump, zar, Ps5ImageConversionTarget.ZArchive);
                foreach (string source in new[] { dump, exfat, ffpkg, pfs, zar })
                {
                    string output = Path.Combine(images, "edited-" + Path.GetFileName(source));
                    await ApplyAsync(source, output, false, Edit());
                    string tree = output;
                    if (File.Exists(output))
                    {
                        tree = Path.Combine(images, "tree");
                        await Jobs.ExtractImageAsync(output, Ps5ImageFormatProbe.Detect(output), tree, new Progress<PackageTaskProgress>(_ => { }), default);
                    }
                    CheckTree(Path.GetFileName(source), tree, dump, expected, textures);
                    if (tree != output) Directory.Delete(tree, true);
                }

                Console.WriteLine($"\n== {label}: package");
                string package = Path.Combine(images, "game.pkg"), copy = Path.Combine(images, "copy.pkg"), direct = Path.Combine(images, "direct.pkg");
                await Ps5DebugPackageBuilder.CreateFromDirectoryAsync(dump, package, new Ps5DebugPackageBuildOptions { ContentId = ContentId });
                string before = Hash(package);
                await ApplyAsync(package, copy, true, Edit());
                Check("the original is untouched", Hash(package) == before);
                CheckPackage("copy", copy, package, expected);
                File.Copy(package, direct);
                await ApplyAsync(direct, string.Empty, true, Edit(direct: true));
                CheckPackage("direct edit", direct, package, expected);
                Check("a direct edit gives the same bytes as a copy", Hash(direct) == Hash(copy));
                Check("nothing is left behind", Directory.GetFiles(images, "*.packwright-*").Length == 0);

                await NoArchiveAsync(images, package, copy, expected, Edit);
                await ManifestAsync(images, package, expected, Edit);

                string tree2 = Path.Combine(images, "tree");
                await Jobs.ExtractPackageAsync(direct, tree2, Passcode, new Progress<PackageTaskProgress>(_ => { }), default);
                foreach (string name in Names)
                    if (!Same(Path.Combine(tree2, "sce_sys", name), expected[name])) Check($"{name} is in the extracted package", false);
                Check("game files are identical after extracting", GameFiles(tree2) == GameFiles(dump));

                // Smaller again: the package gets shorter and must end where it should.
                byte[] tiny = Music(64, 3);
                PkgRepackager.ReplaceEntriesInPlace(direct, new Dictionary<uint, byte[]> { [0x1240] = tiny, [0x1220] = expected["icon0.png"],
                    [0x12A0] = expected["icon0.dds"], [0x1006] = expected["icon0.png"], [0x12C0] = expected["icon0.dds"] }, Ps5BuildKeys.Current, Passcode);
                Check("a second edit makes the package smaller", new FileInfo(direct).Length < new FileInfo(copy).Length);
                CheckPackage("smaller", direct, package, new Dictionary<string, byte[]> { ["snd0.at9"] = tiny, ["pic1.png"] = expected["icon0.png"] });
                if (textures) await CutOffAsync(images, package, expected["snd0.at9"], Edit);
            }
        }
        finally
        {
            TemporaryFolders.Configure(null, nextToOutput: false);
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        Console.WriteLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Some packages have no install metadata archive at the end. They can be edited too, and get none.</summary>
    private static async Task NoArchiveAsync(string folder, string package, string edited, IReadOnlyDictionary<string, byte[]> expected, Func<bool, MetadataEdit> edit)
    {
        string bare = Path.Combine(folder, "bare.pkg"), copy = Path.Combine(folder, "bare-copy.pkg"), direct = Path.Combine(folder, "bare-direct.pkg");
        File.Copy(package, bare);
        long end = ContainerEnd(bare);
        using (var file = new FileStream(bare, FileMode.Open, FileAccess.ReadWrite)) file.SetLength(end);
        string before = Hash(bare);
        await ApplyAsync(bare, copy, true, edit(false));
        Check("without an archive: the original is untouched", Hash(bare) == before);
        CheckPackage("without an archive, copy", copy, bare, expected);
        File.Copy(bare, direct);
        await ApplyAsync(direct, string.Empty, true, edit(true));
        CheckPackage("without an archive, direct edit", direct, bare, expected);
        Check("without an archive: both ways give the same bytes", Hash(direct) == Hash(copy));
        Check("without an archive: all else is as in the package that has one", Hash(copy) == Hash(edited, 0, ContainerEnd(edited)));

        // A failure after writing must put this kind of package back as well.
        File.Copy(bare, direct, true);
        string? error = Failure(() => PkgRepackager.ReplaceEntriesInPlace(direct, new Dictionary<uint, byte[]> { [0x1240] = expected["snd0.at9"] },
            Ps5BuildKeys.Current, Passcode, onWritten: () => throw new IOException("made to fail")));
        Check("without an archive: a failed edit is undone", error == "made to fail" && Hash(direct) == before);
        Check("without an archive: nothing is left behind", Directory.GetFiles(folder, "bare*.packwright-*").Length == 0);
    }

    /// <summary>Some packages carry a manifest that repeats sizes, digests, entries and the title. It must follow an edit.</summary>
    private static async Task ManifestAsync(string folder, string package, IReadOnlyDictionary<string, byte[]> expected, Func<bool, MetadataEdit> edit)
    {
        // The tests' own packages have none, so one is written for this package from what it holds.
        string path = Path.Combine(folder, "manifest.pkg");
        byte[] file = File.ReadAllBytes(package);
        int end = (int)ContainerEnd(package), start;
        using (PkgPackage opened = PkgPackage.Open(package, Passcode)) start = (int)opened.CntOffset;
        InstallManifest.Facts facts = InstallManifest.Read(file[start..end], start);
        string Digest(byte[] value) => "\n      " + string.Join(" ", value.Take(16).Select(b => $"0x{b:x2}")) + "\n      " + string.Join(" ", value.Skip(16).Select(b => $"0x{b:x2}")) + "\n    ";
        var entries = facts.Entries.Where(entry => !PkgEntryTable.IsSystem(entry.Id)).OrderBy(entry => entry.Offset).ToArray();
        string xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<package-configuration version=\"1.0\">\n  <config version=\"{facts.Texts["contentVersion"]}\" metadata=\"0\">\n" +
            string.Concat(facts.Numbers.Select(pair => $"    <{pair.Key}>{(pair.Key == "package-size" ? pair.Value.ToString() : $"0x{pair.Value:x16}")}</{pair.Key}>\n")) +
            string.Concat(facts.Digests.Select(pair => $"    <{pair.Key}>{Digest(pair.Value)}</{pair.Key}>\n")) +
            string.Concat(facts.Texts.Select(pair => $"    <{pair.Key}>{pair.Value}</{pair.Key}>\n")) + "    <made-up>0x0000000000001234</made-up>\n  </config>\n" +
            $"  <entries nth-of-image=\"1\" num=\"{entries.Length}\">\n" +
            string.Concat(entries.Select(entry => $"    <entry offset=\"0x{entry.Offset:x8}\" size=\"0x{entry.Size:x8}\" name=\"{PkgEntryTable.NameOf(entry.Id)}\"/>\n")) +
            "  </entries>\n  <chunkinfo size=\"400\"><titleName>Starlight Courier</titleName></chunkinfo>\n</package-configuration>\n";
        var archive = new MemoryStream();
        using (var from = new System.IO.Compression.ZipArchive(new MemoryStream(file, end, file.Length - end)))
        using (var to = new System.IO.Compression.ZipArchive(archive, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var member in from.Entries)
            {
                using Stream read = member.Open(), write = to.CreateEntry(member.FullName, System.IO.Compression.CompressionLevel.NoCompression).Open();
                read.CopyTo(write);
            }
            using Stream manifest = to.CreateEntry("common/pfsimage.xml", System.IO.Compression.CompressionLevel.NoCompression).Open();
            manifest.Write(System.Text.Encoding.UTF8.GetBytes(xml));
        }
        File.WriteAllBytes(path, [.. file[..end], .. archive.ToArray()]);

        MetadataEdit change = edit(true);
        change.Title = "Starlight & Sons <2>";
        await ApplyAsync(path, string.Empty, true, change);
        CheckPackage("with a manifest", path, package, expected);
        file = File.ReadAllBytes(path);
        end = (int)ContainerEnd(path);
        byte[] result = InstallArchive.Read(file[end..], InstallManifest.FileName) ?? [];
        IReadOnlyList<string> wrong = InstallManifest.Wrong(result, InstallManifest.Read(file[start..end], start)).Where(name => name != "titleName").ToArray();
        Check("with a manifest: it describes the edited package", result.Length > 0 && wrong.Count == 0, string.Join(", ", wrong));
        string text = System.Text.Encoding.UTF8.GetString(result);
        Check("with a manifest: the new title is written, and only where the title is", text.Contains("<titleName>Starlight &amp; Sons &lt;2&gt;</titleName>") &&
            text.Contains("<chunkinfo size=\"400\"><titleName>Starlight Courier</titleName>"));
        Check("with a manifest: the rest of it stays", text.Contains("<made-up>0x0000000000001234</made-up>"));
        var document = System.Xml.Linq.XDocument.Parse(text);
        string[] names = document.Descendants("entry").Select(entry => (string)entry.Attribute("name")!).ToArray();
        Check("with a manifest: it lists every picture and the music once", Names.All(name => names.Count(other => other == name) == 1), string.Join(" ", names));
    }

    private static long ContainerEnd(string path)
    {
        using PkgPackage package = PkgPackage.Open(path, Passcode);
        return package.Segments.First(segment => segment.Name == "SI").Offset;
    }

    /// <summary>Failures, cancelling and a crash during a direct edit: the old package must come back byte for byte.</summary>
    private static async Task CutOffAsync(string folder, string package, byte[] music, Func<bool, MetadataEdit> edit)
    {
        Console.WriteLine("\n== a direct edit that goes wrong");
        string victim = Path.Combine(folder, "victim.pkg"), undo = victim + ".packwright-undo", saved = Path.Combine(folder, "saved.undo");
        File.Copy(package, victim);
        string before = Hash(victim);
        var change = new Dictionary<uint, byte[]> { [0x1240] = music };

        string? error = Failure(() => PkgRepackager.ReplaceEntriesInPlace(victim, change, Ps5BuildKeys.Current, Passcode,
            onWritten: () =>
            {
                Check("the package was changed at this point", HashShared(victim) != before);
                throw new IOException("made to fail");
            }));
        Check("a failure after writing puts the old bytes back", error == "made to fail" && Hash(victim) == before);
        Check("and leaves nothing behind", Directory.GetFiles(folder, "victim.pkg.packwright-*").Length == 0);

        // A wrong byte in what was written is found by the check, and undone.
        error = Failure(() => PkgRepackager.ReplaceEntriesInPlace(victim, change, Ps5BuildKeys.Current, Passcode, onWritten: () =>
        {
            using PkgPackage opened = PkgPackage.Open(victim, Passcode);
            long at = opened.CntOffset + opened.Entries.First(e => e.Id == 0x1240).Offset + 100;
            using var file = new FileStream(victim, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            file.Position = at;
            int value = file.ReadByte();
            file.Position = at;
            file.WriteByte((byte)(value ^ 1));
        }));
        Check("a wrong byte is noticed and undone", error is not null && Hash(victim) == before, error ?? "no error");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            error = Failure(() => PkgRepackager.ReplaceEntriesInPlace(victim, change, Ps5BuildKeys.Current, Passcode, null, cancelled.Token));
            Check("cancelling changes nothing", error is not null && Hash(victim) == before && Directory.GetFiles(folder, "victim.pkg.packwright-*").Length == 0);
        }

        // A power cut: the undo file is there and the package is half written. The undo file is taken from a real edit.
        long tailStart;
        using (PkgPackage opened = PkgPackage.Open(victim, Passcode)) tailStart = opened.CntOffset;
        Failure(() => PkgRepackager.ReplaceEntriesInPlace(victim, change, Ps5BuildKeys.Current, Passcode, progress: new Inline(stage =>
        {
            if (stage == "Finalize") File.Copy(undo, saved, true);
        })));
        using (var file = new FileStream(victim, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = tailStart + 5000;
            file.Write(new byte[70_000]);
            file.SetLength(file.Length + 123_456);
            file.Position = 0x40;
            file.Write(new byte[64]);
        }
        File.Copy(saved, undo);
        Check("a cut-off edit is recognised", PkgRepackager.NeedsRecovery(victim));
        Check("and put back byte for byte", Ps5PackageMetadataEditor.RecoverInterruptedEdit(victim) && Hash(victim) == before && !File.Exists(undo));
        Check("doing it again does nothing", !Ps5PackageMetadataEditor.RecoverInterruptedEdit(victim) && Hash(victim) == before);

        // The undo file must not be used on another package that took the same name.
        string other = Path.Combine(folder, "other.pkg");
        File.Copy(Path.Combine(folder, "copy.pkg"), other);
        using (var file = new FileStream(other, FileMode.Open, FileAccess.ReadWrite)) { file.Position = 0x10000 + 0x370; file.WriteByte(0x5A); file.WriteByte(0xA5); }
        string otherHash = Hash(other);
        File.Copy(saved, other + ".packwright-undo");
        error = Failure(() => PkgRepackager.Recover(other));
        Check("another package with the same name is left alone", error is not null && Hash(other) == otherHash);
        byte[] damaged = File.ReadAllBytes(saved);
        damaged[^10] ^= 1;
        File.WriteAllBytes(undo, damaged);
        error = Failure(() => PkgRepackager.Recover(victim));
        Check("damaged saved data is not used", error is not null && Hash(victim) == before);
        File.Delete(undo);

        // What a direct edit refuses.
        MetadataEdit rename = edit(true);
        rename.ContentId = "EP9999-PPSA99101_00-STARLIGHTCOURIER";
        string? refused = null;
        try { await ApplyAsync(victim, string.Empty, true, rename); } catch (InvalidDataException ex) { refused = ex.Message; }
        Check("a new Content ID is refused and nothing is written", refused?.Contains("cannot be changed directly") == true && Hash(victim) == before);
        MetadataEdit wrong = edit(true);
        wrong.MusicPath = wrong.IconPath;
        refused = null;
        try { await ApplyAsync(victim, string.Empty, true, wrong); } catch (InvalidDataException ex) { refused = ex.Message; }
        Check("a file that is not ATRAC9 is refused", refused?.Contains("ATRAC9") == true && Hash(victim) == before);
    }

    private static void CheckPackage(string label, string path, string original, IReadOnlyDictionary<string, byte[]> expected)
    {
        using PkgPackage package = PkgPackage.Open(path, Passcode), source = PkgPackage.Open(original, Passcode);
        string[] wrong = expected.Where(file =>
        {
            uint id = PkgEntryTable.IdOf(file.Key)!.Value;
            PkgEntry? entry = package.Entries.FirstOrDefault(e => e.Id == id);
            return entry is null || !package.ReadEntry(entry).AsSpan().SequenceEqual(file.Value);
        }).Select(file => file.Key).ToArray();
        Check($"{label}: the new files read back", wrong.Length == 0, string.Join(", ", wrong));
        PkgCheck[] failures = PkgValidator.Validate(package, decodeContent: true).Failures.ToArray();
        Check($"{label}: the package validates", failures.Length == 0, string.Join("; ", failures.Select(f => f.Name + ": " + f.Detail)));
        string[] digests = package.CheckContainerDigests().Where(result => !result.Ok).Select(result => result.Name).ToArray();
        Check($"{label}: every digest matches", digests.Length == 0, string.Join(", ", digests));
        Check($"{label}: the game data is untouched", package.CntOffset == source.CntOffset && Hash(path, 0x10000, package.CntOffset) == Hash(original, 0x10000, source.CntOffset));

        // The checksum table must describe the whole file as it is now.
        (string _, long offset, long size) = package.Segments.First(segment => segment.Name == "SI");
        if (source.Segments.First(segment => segment.Name == "SI").Size == 0)
        {
            Check($"{label}: still ends with its container", size == 0 && offset == new FileInfo(path).Length);
            return;
        }
        byte[] file = File.ReadAllBytes(path);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(file, (int)offset, (int)size));
        using Stream member = zip.Entries.First(e => e.Name == "playgo-chunk.crc").Open();
        var table = new MemoryStream();
        member.CopyTo(table);
        byte[] crc = table.ToArray();
        bool good = crc.Length == offset / 0x10000 * 4;
        for (int i = 0; good && i < crc.Length / 4; i++)
            good = Packwright.Pkg.Util.Crc32C.Compute(file.AsSpan(i * 0x10000, 0x10000)) == BitConverter.ToUInt32(crc, i * 4);
        Check($"{label}: the checksum table matches the file", good && offset + size == file.Length);
    }

    private static void CheckTree(string label, string tree, string original, IReadOnlyDictionary<string, byte[]> expected, bool textures)
    {
        var problems = new List<string>();
        foreach (string name in Names)
        {
            string path = Path.Combine(tree, "sce_sys", name);
            if (name.EndsWith(".dds") && !textures) { if (File.Exists(path)) problems.Add(name + " appeared"); }
            else if (!Same(path, expected[name])) problems.Add(name + " is wrong");
        }
        if (GameFiles(tree) != GameFiles(original)) problems.Add("game files changed");
        Check($"{label}: artwork and music replaced, game files identical", problems.Count == 0, string.Join(", ", problems));
    }

    private static Task ApplyAsync(string source, string output, bool package, MetadataEdit edit) =>
        MetadataEditor.ApplyAsync(source, output, package, edit, Passcode, string.Empty, new Progress<PackageTaskProgress>(_ => { }), CancellationToken.None);

    private static string MakeDump(string root, bool artwork)
    {
        string sys = Path.Combine(root, "sce_sys");
        Directory.CreateDirectory(sys);
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(sys, "param.json"),
            """{"titleId":"PPSA99101","contentId":"UP9999-PPSA99101_00-STARLIGHTCOURIER","contentVersion":"01.000.000","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Starlight Courier"}}}""");
        if (artwork)
        {
            foreach ((string name, int width, int height, int shade) in new[] { ("icon0", 512, 512, 10), ("pic0", 640, 360, 20), ("pic1", 640, 360, 30) })
            {
                byte[] png = Picture(width, height, shade);
                File.WriteAllBytes(Path.Combine(sys, name + ".png"), png);
                File.WriteAllBytes(Path.Combine(sys, name + ".dds"), Ps5DdsEncoder.EncodePng(png));
            }
            File.WriteAllBytes(Path.Combine(sys, "snd0.at9"), Music(50_000, 2));
        }
        var random = new Random(7);
        foreach (int size in new[] { 5 << 20, 1 << 20, 4096 })
        {
            byte[] data = new byte[size];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(root, "data", $"file{size}.bin"), data);
        }
        return root;
    }

    private static byte[] Picture(int width, int height, int shade)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4] = (byte)(i % width * 255 / width);
            rgba[i * 4 + 1] = (byte)(i / width * 255 / height);
            rgba[i * 4 + 2] = (byte)shade;
            rgba[i * 4 + 3] = 255;
        }
        return Ps5ImageCodec.EncodePng(rgba, width, height);
    }

    // A WAVE file with the header ATRAC9 uses; the sound itself is noise.
    private static byte[] Music(int length, int seed)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write("RIFF"u8); writer.Write(length + 68); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(52);
        writer.Write((ushort)0xFFFE); writer.Write((ushort)2); writer.Write(48000); writer.Write(18000); writer.Write((ushort)192);
        writer.Write((ushort)0); writer.Write((ushort)34); writer.Write((ushort)256); writer.Write(3);
        writer.Write(new Guid("47E142D2-36BA-4D8D-88FC-61654F8C836C").ToByteArray());
        writer.Write(new byte[12]);
        byte[] sound = new byte[length];
        new Random(seed).NextBytes(sound);
        writer.Write("data"u8); writer.Write(length); writer.Write(sound);
        return memory.ToArray();
    }

    private static string GameFiles(string root) =>
        string.Join("|", Directory.GetFiles(Path.Combine(root, "data"), "file*").Order().Select(file => Path.GetFileName(file) + Hash(file)));

    private static bool Same(string path, byte[] data) => File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data);

    private static string Hash(string path) => HashShared(path);

    private static string HashShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static string Hash(string path, long from, long to)
    {
        byte[] data = new byte[to - from];
        using FileStream file = File.OpenRead(path);
        file.Position = from;
        file.ReadExactly(data);
        return Convert.ToHexString(SHA256.HashData(data));
    }

    private static string? Failure(Action action)
    {
        try { action(); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    private static void Check(string what, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}{(ok || detail.Length == 0 ? string.Empty : ": " + detail)}");
        if (!ok) _failures++;
    }

    private sealed class Inline(Action<string> action) : IProgress<PkgBuildProgress>
    {
        public void Report(PkgBuildProgress value) => action(value.Stage);
    }
}
