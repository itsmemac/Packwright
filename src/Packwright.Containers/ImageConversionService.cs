using UFS2Tool;

namespace Packwright.Containers;

public enum Ps5ImageConversionTarget
{
    Exfat,
    Ffpkg,
    Ffpfsc,
    ZArchive
}

public sealed record Ps5ImageConversionProgress(string Stage, long Completed, long Total);

public sealed class Ps5ImageConversionResult
{
    public required string OutputPath { get; init; }
    public required Ps5ImageFormat SourceFormat { get; init; }
    public required Ps5ImageConversionTarget Target { get; init; }
    public required long SourceBytes { get; init; }
    public required long OutputBytes { get; init; }
    public required int FileCount { get; init; }
}

public sealed class FfpkgBuildOptions
{
    public int BlockSize { get; init; } = 32768;
    public int FragmentSize { get; init; } = 4096;
    public int BytesPerInode { get; init; } = 262144;
    public int MinFreePercent { get; init; }
}

/// <summary>
/// Converts between PS5 dump folders and the exFAT, FFPKG (UFS2), and FFPFSC image formats.
/// Filesystem images are extracted to a temporary tree and rebuilt in the target format; a ZArchive is written
/// straight from the image's files, and wrapping a
/// filesystem image into FFPFSC is done directly without extraction.
/// </summary>
public static class Ps5ImageConversionService
{
    private const int MaximumUnwrapDepth = 4;

    public static Ps5ImageFormat DetectSource(string path) =>
        Directory.Exists(path) ? Ps5ImageFormat.Unknown : Ps5ImageFormatProbe.Detect(path);

    public static bool IsSupported(Ps5ImageFormat source, Ps5ImageConversionTarget target) => (source, target) switch
    {
        (Ps5ImageFormat.Exfat, Ps5ImageConversionTarget.Ffpkg) => true,
        (Ps5ImageFormat.Exfat, Ps5ImageConversionTarget.Ffpfsc) => true,
        (Ps5ImageFormat.Exfat, Ps5ImageConversionTarget.ZArchive) => true,
        (Ps5ImageFormat.Ufs2, Ps5ImageConversionTarget.ZArchive) => true,
        (Ps5ImageFormat.Pfs, Ps5ImageConversionTarget.ZArchive) => true,
        (Ps5ImageFormat.ZArchive, Ps5ImageConversionTarget.Exfat) => true,
        (Ps5ImageFormat.ZArchive, Ps5ImageConversionTarget.Ffpkg) => true,
        (Ps5ImageFormat.ZArchive, Ps5ImageConversionTarget.Ffpfsc) => true,
        (Ps5ImageFormat.Ufs2, Ps5ImageConversionTarget.Exfat) => true,
        (Ps5ImageFormat.Ufs2, Ps5ImageConversionTarget.Ffpfsc) => true,
        (Ps5ImageFormat.Pfs, Ps5ImageConversionTarget.Exfat) => true,
        (Ps5ImageFormat.Pfs, Ps5ImageConversionTarget.Ffpkg) => true,
        (Ps5ImageFormat.Pfs, Ps5ImageConversionTarget.Ffpfsc) => true,
        _ => false
    };

    public static async Task<Ps5ImageConversionResult> ConvertAsync(string sourcePath, string outputPath,
        Ps5ImageConversionTarget target, bool overwrite = false,
        IProgress<Ps5ImageConversionProgress>? progress = null, CancellationToken cancellationToken = default,
        ExfatBuildOptions? exfatOptions = null, FfpfscBuildOptions? ffpfscOptions = null,
        FfpkgBuildOptions? ffpkgOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string sourceFull = Path.GetFullPath(sourcePath);
        string outputFull = Path.GetFullPath(outputPath);
        bool isDirectory = Directory.Exists(sourceFull);
        if (!isDirectory && !File.Exists(sourceFull))
            throw new FileNotFoundException("The source image or dump folder does not exist.", sourceFull);

        if (!isDirectory)
        {
            if (string.Equals(sourceFull, outputFull, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The output path must be different from the source image.");
            if (File.Exists(outputFull) && !overwrite)
                throw new IOException($"The output file already exists: {outputFull}");
        }

        Ps5ImageFormat sourceFormat = isDirectory ? Ps5ImageFormat.Unknown : Ps5ImageFormatProbe.Detect(sourceFull);
        long sourceBytes = isDirectory ? 0 : new FileInfo(sourceFull).Length;

        // Direct wrap: a filesystem image becomes an FFPFSC without an extraction round trip.
        if (!isDirectory && target == Ps5ImageConversionTarget.Ffpfsc &&
            sourceFormat is Ps5ImageFormat.Exfat or Ps5ImageFormat.Ufs2)
        {
            string innerName = Path.GetFileName(sourceFull);
            FfpfscBuildOptions wrapOptions = ffpfscOptions is null
                ? new FfpfscBuildOptions { InnerFileName = innerName, OverwriteExisting = overwrite }
                : new FfpfscBuildOptions
                {
                    PfsBlockSize = ffpfscOptions.PfsBlockSize,
                    CaseInsensitive = ffpfscOptions.CaseInsensitive,
                    OverwriteExisting = overwrite,
                    InnerFileName = innerName,
                    BuildTimestampUnixSeconds = ffpfscOptions.BuildTimestampUnixSeconds,
                    Compression = ffpfscOptions.Compression
                };
            FfpfscBuildResult build = await FfpfscImage.CreateFromImageAsync(sourceFull, outputFull,
                wrapOptions,
                progress is null ? null : new Progress<FfpfscProgress>(value =>
                    progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                cancellationToken).ConfigureAwait(false);
            return new Ps5ImageConversionResult
            {
                OutputPath = outputFull,
                SourceFormat = sourceFormat,
                Target = target,
                SourceBytes = sourceBytes,
                OutputBytes = build.ContainerLength,
                FileCount = 1
            };
        }

        if (!isDirectory && !IsSupported(sourceFormat, target))
            throw new InvalidDataException(
                $"Converting {sourceFormat} to {target} is not supported.");

        // An image becomes a ZArchive by reading its files straight out of it: no unpacked copy in the temporary folder.
        if (!isDirectory && target == Ps5ImageConversionTarget.ZArchive)
            return await StreamImageToZArchiveAsync(sourceFull, sourceFormat, sourceBytes, outputFull, overwrite, progress,
                cancellationToken).ConfigureAwait(false);

        string? tempRoot = null;
        string? tempOutput = null;
        try
        {
            string tree;
            int fileCount;
            if (isDirectory)
            {
                tree = sourceFull;
                fileCount = Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories).Count();
            }
            else
            {
                tempRoot = TemporaryFolders.Create("convert", outputFull);
                tree = Path.Combine(tempRoot, "tree");
                await ExtractAsync(sourceFull, tree, sourceFormat, progress, cancellationToken).ConfigureAwait(false);
                fileCount = Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories).Count();
            }

            string outputDirectory = Path.GetDirectoryName(outputFull)
                ?? throw new IOException("The output path has no parent folder: " + outputFull);
            Directory.CreateDirectory(outputDirectory);
            tempOutput = outputFull + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await BuildAsync(tree, tempOutput, target, BuildVolumeName(sourceFull), progress, cancellationToken, exfatOptions, ffpfscOptions, ffpkgOptions)
                .ConfigureAwait(false);
            await VerifyOutputAsync(tempOutput, target, progress, cancellationToken).ConfigureAwait(false);

            long outputBytes = new FileInfo(tempOutput).Length;
            File.Move(tempOutput, outputFull, overwrite);
            tempOutput = null;
            return new Ps5ImageConversionResult
            {
                OutputPath = outputFull,
                SourceFormat = sourceFormat,
                Target = target,
                SourceBytes = sourceBytes,
                OutputBytes = outputBytes,
                FileCount = fileCount
            };
        }
        finally
        {
            if (tempOutput is not null) TryDelete(tempOutput);
            if (tempRoot is not null && Directory.Exists(tempRoot)) TryDeleteDirectory(tempRoot);
        }
    }

    private static async Task<Ps5ImageConversionResult> StreamImageToZArchiveAsync(string source, Ps5ImageFormat format,
        long sourceBytes, string output, bool overwrite, IProgress<Ps5ImageConversionProgress>? progress,
        CancellationToken cancellationToken)
    {
        switch (format)
        {
            case Ps5ImageFormat.Exfat:
            {
                await using var image = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
                using var volume = new ExfatVolume(image, leaveOpen: true);
                return await WriteZArchiveAsync(volume.Entries.Select(entry => new ZArchiveSourceEntry(entry.Path, entry.IsDirectory, entry.Size)),
                    volume.OpenFile, output, overwrite, format, sourceBytes, progress, cancellationToken).ConfigureAwait(false);
            }
            case Ps5ImageFormat.Ufs2:
            {
                using var volume = new Ufs2Volume(source);
                return await WriteZArchiveAsync(volume.Entries.Select(entry => new ZArchiveSourceEntry(entry.Path, entry.IsDirectory, entry.Size)),
                    volume.OpenFile, output, overwrite, format, sourceBytes, progress, cancellationToken).ConfigureAwait(false);
            }
            case Ps5ImageFormat.Pfs:
            {
                // Unwrap nested containers the way extraction does; every layer stays open while its payload is read.
                var layers = new List<FfpfscVolume> { FfpfscVolume.Open(source) };
                try
                {
                    while (layers[^1].InnerFilesystemKind == FfpfscInnerFilesystemKind.Pfs)
                    {
                        if (layers.Count > MaximumUnwrapDepth)
                            throw new InvalidDataException("The FFPFSC image nests more than four container layers.");
                        FfpfscVolume outer = layers[^1];
                        layers.Add(FfpfscVolume.Open(outer.PayloadStream, outer.Path + "!" + outer.Info.InnerFileName, leaveOpen: true));
                    }
                    FfpfscVolume volume = layers[^1];
                    return await WriteZArchiveAsync(volume.Entries.Select(entry => new ZArchiveSourceEntry(entry.Path, entry.IsDirectory, entry.Size)),
                        volume.OpenFile, output, overwrite, format, sourceBytes, progress, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    for (int i = layers.Count - 1; i >= 0; i--) layers[i].Dispose();
                }
            }
            default:
                throw new InvalidDataException($"Converting {format} to {Ps5ImageConversionTarget.ZArchive} is not supported.");
        }
    }

    /// <summary>
    /// Writes a ZArchive from files read straight out of a source (an image, or a package's file system) next to
    /// <paramref name="outputPath"/>, verifies it and moves it into place. Nothing goes to the temporary folder.
    /// </summary>
    public static async Task<Ps5ImageConversionResult> WriteZArchiveAsync(IEnumerable<ZArchiveSourceEntry> entries,
        Func<string, Stream> openFile, string outputPath, bool overwrite, Ps5ImageFormat sourceFormat, long sourceBytes,
        IProgress<Ps5ImageConversionProgress>? progress, CancellationToken cancellationToken)
    {
        string outputFull = Path.GetFullPath(outputPath);
        if (File.Exists(outputFull) && !overwrite)
            throw new IOException($"The output file already exists: {outputFull}");
        string outputDirectory = Path.GetDirectoryName(outputFull)
            ?? throw new IOException("The output path has no parent folder: " + outputFull);
        Directory.CreateDirectory(outputDirectory);
        string? tempOutput = outputFull + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ZArchiveBuildResult build = await ZArchiveImage.CreateFromEntriesAsync(entries, openFile, tempOutput,
                progress is null ? null : new Progress<FfpfscProgress>(value =>
                    progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                cancellationToken).ConfigureAwait(false);
            await VerifyOutputAsync(tempOutput, Ps5ImageConversionTarget.ZArchive, progress, cancellationToken).ConfigureAwait(false);
            long outputBytes = new FileInfo(tempOutput).Length;
            File.Move(tempOutput, outputFull, overwrite);
            tempOutput = null;
            return new Ps5ImageConversionResult
            {
                OutputPath = outputFull,
                SourceFormat = sourceFormat,
                Target = Ps5ImageConversionTarget.ZArchive,
                SourceBytes = sourceBytes,
                OutputBytes = outputBytes,
                FileCount = build.FileCount
            };
        }
        finally
        {
            if (tempOutput is not null) TryDelete(tempOutput);
        }
    }

    private static async Task ExtractAsync(string source, string tree, Ps5ImageFormat format,
        IProgress<Ps5ImageConversionProgress>? progress, CancellationToken cancellationToken)
    {
        switch (format)
        {
            case Ps5ImageFormat.Exfat:
                await ExfatImage.ExtractDirectoryAsync(source, tree,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageFormat.Ufs2:
                await Ufs2Operations.ExtractAsync(source, tree,
                    progress is null ? null : new Progress<Ufs2Progress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.Completed, value.Total))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageFormat.ZArchive:
                await ZArchiveImage.ExtractToDirectoryAsync(source, tree, overwrite: true,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageFormat.Pfs:
                await FfpfscImage.ExtractToDirectoryAsync(source, tree, overwrite: true,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException("The source image format is not supported.");
        }
    }

    private static async Task BuildAsync(string tree, string output, Ps5ImageConversionTarget target,
        string volumeName, IProgress<Ps5ImageConversionProgress>? progress, CancellationToken cancellationToken,
        ExfatBuildOptions? exfatOptions, FfpfscBuildOptions? ffpfscOptions, FfpkgBuildOptions? ffpkgOptions)
    {
        switch (target)
        {
            case Ps5ImageConversionTarget.Exfat:
                await ExfatImage.WriteDirectoryAsync(tree, output, exfatOptions ?? new ExfatBuildOptions(),
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.Ffpkg:
                FfpkgBuildOptions options = ffpkgOptions ?? new FfpkgBuildOptions();
                await Ufs2Operations.CreateFromDirectoryAsync(tree, output, volumeName,
                    progress is null ? null : new Progress<Ufs2Progress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.Completed, value.Total))),
                    cancellationToken, options.BlockSize, options.FragmentSize, options.BytesPerInode,
                    options.MinFreePercent).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.Ffpfsc:
                await FfpfscImage.CreateFromDirectoryAsync(tree, output, ffpfscOptions ?? new FfpfscBuildOptions(),
                    exfatOptions,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.ZArchive:
                await ZArchiveImage.CreateFromDirectoryAsync(tree, output,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException("The target image format is not supported.");
        }
    }

    private static async Task VerifyOutputAsync(string output, Ps5ImageConversionTarget target,
        IProgress<Ps5ImageConversionProgress>? progress, CancellationToken cancellationToken)
    {
        switch (target)
        {
            case Ps5ImageConversionTarget.Exfat:
                await ExfatImage.VerifyAsync(output,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.Ffpkg:
                await Ufs2Operations.VerifyAsync(output,
                    progress is null ? null : new Progress<Ufs2Progress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.Completed, value.Total))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.Ffpfsc:
                await FfpfscImage.VerifyAsync(output, null,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
            case Ps5ImageConversionTarget.ZArchive:
                await ZArchiveImage.VerifyAsync(output,
                    progress is null ? null : new Progress<FfpfscProgress>(value =>
                        progress.Report(new Ps5ImageConversionProgress(value.Stage, value.BytesProcessed, value.TotalBytes))),
                    cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private static string BuildVolumeName(string sourcePath)
    {
        string name = Path.GetFileNameWithoutExtension(sourcePath);
        string sanitized = new string(name.Where(value => value is >= ' ' and <= '~' &&
            value is not '"' and not '*' and not '/' and not ':' and not '<' and not '>' and not '?' and not '\\' and not '|')
            .ToArray()).Trim(' ', '.');
        return sanitized.Length == 0 ? "PS5_GAME" : sanitized;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
