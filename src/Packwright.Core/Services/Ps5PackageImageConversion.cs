using Packwright.Core.Models;
using Packwright.Containers;

namespace Packwright.Core.Services;

/// <summary>
/// Converts a PS5 debug package into a standalone filesystem image (exFAT, FFPKG/UFS2 or FFPFSC).
/// The package's readable content (inner PFS files plus outer CNT metadata such as
/// <c>sce_sys/param.json</c>, artwork and trophies) is materialized to a temporary tree unchanged, with
/// no file left out, then rebuilt in the target format. A ZArchive is written straight from the package's files instead.
/// </summary>
public static class Ps5PackageImageConversion
{
    public static async Task<Ps5ImageConversionResult> ConvertAsync(string packagePath, string outputPath,
        Ps5ImageConversionTarget target, bool overwrite = false,
        IProgress<Ps5ImageConversionProgress>? progress = null, CancellationToken cancellationToken = default,
        ExfatBuildOptions? exfatOptions = null, FfpfscBuildOptions? ffpfscOptions = null,
        FfpkgBuildOptions? ffpkgOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        Ps5GameInfo game = new Ps5PkgGameReader().Read(packagePath);
        if (game.SourceKind != Ps5SourceKind.Ps5Package)
            throw new InvalidDataException("The source is not a PS5 package.");

        string packageFull = Path.GetFullPath(packagePath);
        string outputFull = Path.GetFullPath(outputPath);
        if (string.Equals(packageFull, outputFull, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The output path must be different from the source package.");

        // A ZArchive is written straight from the package's files, without unpacking them to the temporary folder.
        if (target == Ps5ImageConversionTarget.ZArchive)
        {
            using IReadOnlyGameFileSystem files = GameFileSystem.Open(game, cancellationToken);
            GameFileRecord[] wanted = files.Files.Where(file => file.RelativePath.Length > 0).ToArray();
            if (wanted.Length == 0)
                throw new InvalidDataException(NoReadableFilesMessage(game));
            return await Ps5ImageConversionService.WriteZArchiveAsync(
                wanted.Select(file => new ZArchiveSourceEntry(GameFileSystem.NormalizePath(file.RelativePath), false, file.Size)),
                path => files.OpenRead(path), outputFull, overwrite, Ps5ImageFormat.Unknown, new FileInfo(packageFull).Length,
                progress, cancellationToken).ConfigureAwait(false);
        }

        string tempRoot = TemporaryFolders.Create("pkg-image", outputFull);
        string tree = Path.Combine(tempRoot, "tree");
        try
        {
            await ExtractCleanTreeAsync(game, tree, progress, cancellationToken).ConfigureAwait(false);
            return await Ps5ImageConversionService.ConvertAsync(tree, outputFull, target, overwrite, progress,
                cancellationToken, exfatOptions, ffpfscOptions, ffpkgOptions).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Explains why a package gave no files, using what the package check itself reports.</summary>
    private static string NoReadableFilesMessage(Ps5GameInfo game)
    {
        string reason = string.Empty;
        try
        {
            if (Packwright.Core.Builders.Ps5DebugPackageBuilder.Validate(game.RootPath) is { IsValid: false } result)
                reason = result.Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                       NotSupportedException or ArgumentException or InvalidOperationException)
        {
            reason = ex.Message;
        }
        reason = reason.Trim().TrimEnd('.');
        return "The package does not expose any readable files." +
               (reason.Length > 0 ? $" The package check says: {reason}." : string.Empty) +
               " The file may be incomplete or damaged (compare its size and checksum with the source), or it may be a " +
               "retail package or need a different passcode.";
    }

    private static async Task ExtractCleanTreeAsync(Ps5GameInfo game, string tree,
        IProgress<Ps5ImageConversionProgress>? progress, CancellationToken cancellationToken)
    {
        using IReadOnlyGameFileSystem files = GameFileSystem.Open(game, cancellationToken);
        GameFileRecord[] wanted = files.Files
            .Where(file => file.RelativePath.Length > 0)
            .ToArray();
        if (wanted.Length == 0)
            throw new InvalidDataException(NoReadableFilesMessage(game));

        long total = wanted.Sum(file => file.Size);
        long completed = 0;
        Directory.CreateDirectory(tree);
        foreach (GameFileRecord file in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = GameFileSystem.NormalizePath(file.RelativePath);
            string target = Path.GetFullPath(Path.Combine(tree, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(Path.GetFullPath(tree) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A package path escapes the extraction root.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using Stream input = files.OpenRead(relative);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.Asynchronous);
            byte[] buffer = new byte[1024 * 1024];
            while (true)
            {
                int read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                completed += read;
                progress?.Report(new Ps5ImageConversionProgress("Extracting package", completed, total));
            }
        }
    }
}
