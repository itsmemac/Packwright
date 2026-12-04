using Packwright.Containers;
using Packwright.Core.Builders;
using Packwright.Core.Services;
using UFS2Tool;

namespace Packwright.SmokeTests;

/// <summary>
/// Converting an image or a package to ZArchive reads its files straight out of the source instead of unpacking them to
/// the temporary folder. For exFAT, FFPKG, FFPFSC (exFAT and UFS2 inside) and a debug package, checks that the archive
/// is byte for byte the one the old way (unpack, then pack the folder) made, while the temporary folder is one that
/// cannot be created, so any use of it fails. Builds a small dump of its own.
/// Usage: SmokeTests zar-stream &lt;work folder&gt;
/// </summary>
internal static class ZarStreamTests
{
    private static int _failures;

    public static async Task<int> Run(string[] args)
    {
        string work = Path.GetFullPath(args[1]);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        try
        {
            string dump = MakeDump(Path.Combine(work, "dump"));
            string images = Path.Combine(work, "images");
            Directory.CreateDirectory(images);
            TemporaryFolders.Configure(Path.Combine(work, "temp"), nextToOutput: false);

            string exfat = Path.Combine(images, "game.exfat");
            string ffpkg = Path.Combine(images, "game.ffpkg");
            string pfsExfat = Path.Combine(images, "game-exfat.ffpfsc");
            string pfsUfs2 = Path.Combine(images, "game-ufs2.ffpfsc");
            string package = Path.Combine(images, "game.pkg");
            await Ps5ImageConversionService.ConvertAsync(dump, exfat, Ps5ImageConversionTarget.Exfat);
            await Ps5ImageConversionService.ConvertAsync(dump, ffpkg, Ps5ImageConversionTarget.Ffpkg);
            await Ps5ImageConversionService.ConvertAsync(exfat, pfsExfat, Ps5ImageConversionTarget.Ffpfsc);
            await Ps5ImageConversionService.ConvertAsync(ffpkg, pfsUfs2, Ps5ImageConversionTarget.Ffpfsc);
            await Ps5DebugPackageBuilder.CreateFromDirectoryAsync(dump, package,
                new Ps5DebugPackageBuildOptions { ContentId = "UP9999-PPSA99998_00-ZARSTREAMTEST000" });

            // Nothing may be written to the temporary folder from here on: point it at a path that cannot exist.
            string blocker = Path.Combine(work, "a file");
            File.WriteAllText(blocker, "not a folder");
            TemporaryFolders.Configure(Path.Combine(blocker, "temp"), nextToOutput: false);

            foreach ((string name, string source, Func<string, Task> unpack) in new (string, string, Func<string, Task>)[]
                     {
                         ("exFAT", exfat, tree => ExfatImage.ExtractDirectoryAsync(exfat, tree)),
                         ("FFPKG", ffpkg, tree => Ufs2Operations.ExtractAsync(ffpkg, tree)),
                         ("FFPFSC with exFAT inside", pfsExfat, tree => FfpfscImage.ExtractToDirectoryAsync(pfsExfat, tree)),
                         ("FFPFSC with UFS2 inside", pfsUfs2, tree => FfpfscImage.ExtractToDirectoryAsync(pfsUfs2, tree)),
                     })
            {
                Console.WriteLine($"\n== {name}");
                string zar = Path.Combine(work, "streamed.zar");
                string? failure = null;
                try { await Ps5ImageConversionService.ConvertAsync(source, zar, Ps5ImageConversionTarget.ZArchive, overwrite: true); }
                catch (Exception ex) { failure = ex.Message; }
                Check("converts without the temporary folder" + (failure is null ? "" : ": " + failure), failure is null);
                if (failure is not null) continue;
                Check("the same bytes as unpacking and packing", await SameAsUnpackedAsync(zar, unpack, work));
                Check("nothing is left next to the output", !Directory.EnumerateFiles(work, "*.tmp").Any());
            }

            Console.WriteLine("\n== debug package");
            {
                string zar = Path.Combine(work, "streamed.zar");
                string? failure = null;
                try { await Ps5PackageImageConversion.ConvertAsync(package, zar, Ps5ImageConversionTarget.ZArchive, overwrite: true); }
                catch (Exception ex) { failure = ex.Message; }
                Check("converts without the temporary folder" + (failure is null ? "" : ": " + failure), failure is null);
                if (failure is null)
                {
                    // The old way unpacked the package's files and packed that folder; an exFAT made from the package
                    // still goes through that same unpacked folder, so unpacking it gives the same tree.
                    TemporaryFolders.Configure(Path.Combine(work, "temp"), nextToOutput: false);
                    string fromPackage = Path.Combine(images, "from-package.exfat");
                    await Ps5PackageImageConversion.ConvertAsync(package, fromPackage, Ps5ImageConversionTarget.Exfat);
                    Check("the same bytes as unpacking and packing",
                        await SameAsUnpackedAsync(zar, tree => ExfatImage.ExtractDirectoryAsync(fromPackage, tree), work));
                    var volume = new ZArchiveVolume(zar);
                    using (volume)
                        Check("has the package's files", volume.Entries.Any(entry => entry.Path.Equals("sce_sys/param.json", StringComparison.OrdinalIgnoreCase)) &&
                                                          volume.Entries.Any(entry => entry.Path.Equals("data/deep/er/big.bin", StringComparison.OrdinalIgnoreCase)));
                }
                Check("a second run refuses to overwrite",
                    await ThrowsAsync<IOException>(() => Ps5PackageImageConversion.ConvertAsync(package, zar, Ps5ImageConversionTarget.ZArchive)));
            }

            Console.WriteLine("\n== a dump folder (unchanged path)");
            {
                string fromFolder = Path.Combine(work, "folder.zar");
                await Ps5ImageConversionService.ConvertAsync(dump, fromFolder, Ps5ImageConversionTarget.ZArchive);
                string fromExfat = Path.Combine(work, "exfat.zar");
                await Ps5ImageConversionService.ConvertAsync(exfat, fromExfat, Ps5ImageConversionTarget.ZArchive);
                Check("the folder and its exFAT image give the same archive",
                    SameFile(fromFolder, fromExfat));

                // The task list shows verify progress as sizes, so it must count bytes, not offset records.
                var reports = new List<FfpfscProgress>();
                await ZArchiveImage.VerifyAsync(fromFolder, new Recorder(reports));
                FfpfscProgress[] blocks = reports.Where(report => report.Stage == "Verifying ZArchive blocks").ToArray();
                long archive = new FileInfo(fromFolder).Length;
                Check("verifying counts the data checked in bytes, up to the data size",
                    blocks.Length > 0 && blocks[^1].BytesProcessed == blocks[^1].TotalBytes &&
                    blocks[^1].TotalBytes > 1024 * 1024 && blocks[^1].TotalBytes <= archive &&
                    blocks.Zip(blocks.Skip(1)).All(pair => pair.First.BytesProcessed <= pair.Second.BytesProcessed));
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

    private static async Task<bool> SameAsUnpackedAsync(string zar, Func<string, Task> unpack, string work)
    {
        string tree = Path.Combine(work, "unpacked");
        string reference = Path.Combine(work, "reference.zar");
        try
        {
            await unpack(tree);
            await ZArchiveImage.CreateFromDirectoryAsync(tree, reference);
            return SameFile(zar, reference);
        }
        finally
        {
            if (Directory.Exists(tree)) Directory.Delete(tree, true);
            File.Delete(reference);
        }
    }

    // Folders in an order that differs between ordinal and case-insensitive sorting, an empty folder, an empty
    // file, files of several blocks, and files at every level.
    private static string MakeDump(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "sce_sys"));
        File.WriteAllText(Path.Combine(root, "sce_sys", "param.json"),
            """{"titleId":"PPSA99998","contentId":"UP9999-PPSA99998_00-ZARSTREAMTEST000","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Zar Stream Test"}}}""");
        var random = new Random(7);
        void Write(string relative, int size, bool compressible)
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] data = new byte[size];
            if (compressible) for (int i = 0; i < size; i++) data[i] = (byte)("texture mesh "[i % 13]);
            else random.NextBytes(data);
            File.WriteAllBytes(path, data);
        }
        Write("eboot.bin", 200_000, false);
        Write("Zeta.dat", 70_000, true);
        Write("alpha.dat", 1, false);
        Write("_under.dat", 0, false);
        Write("data/deep/er/big.bin", 5 * 1024 * 1024 + 3, false);
        Write("data/deep/text.txt", 300_000, true);
        Write("data/Bravo/b.bin", 65_536, false);
        Write("data/alpha/a.bin", 65_537, true);
        Write("Data2/x.bin", 4096, false);
        Directory.CreateDirectory(Path.Combine(root, "data", "empty"));
        return root;
    }

    // Records reports on the calling thread, in order (Progress<T> would post them later).
    private sealed class Recorder(List<FfpfscProgress> reports) : IProgress<FfpfscProgress>
    {
        public void Report(FfpfscProgress value) => reports.Add(value);
    }

    private static bool SameFile(string a, string b) => File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return true; }
        return false;
    }

    private static void Check(string what, bool ok)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }
}
