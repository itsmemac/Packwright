using System.Text.Json.Nodes;
using Packwright.Core.Builders;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Writer;

namespace Packwright.Core.Services;

/// <summary>
/// Edits a debug package's details (param.json, artwork) without rebuilding it: the inner image is copied as it is and
/// only the metadata container is written again. This works while the content id stays the same.
/// </summary>
public static class Ps5PackageMetadataEditor
{
    /// <summary>
    /// Writes <paramref name="targetPath"/> from <paramref name="sourcePath"/> with a patched param.json and the given sce_sys
    /// files (by name, for example icon0.png; each PNG also gets its texture). Returns false, and writes nothing, when the
    /// package needs a full rebuild instead (the patch changes the content id, the package is not a readable debug package).
    /// </summary>
    /// <param name="direct">Change the package itself instead of a copy that replaces it. Source and target must be the same.</param>
    public static Task<bool> TryEditAsync(string sourcePath, string targetPath, Func<byte[], byte[]> patchParam,
        IReadOnlyDictionary<string, byte[]> files, bool direct, string passcode, IProgress<Ps5DebugPackageProgress>? progress,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            string source = Path.GetFullPath(sourcePath);
            string target = Path.GetFullPath(targetPath);
            string staging = target + ".packwright-new";
            bool inPlace = string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
            if (direct && !inPlace) throw new ArgumentException("A direct edit has no separate output.", nameof(direct));
            PkgRepackager.Recover(source);      // an earlier direct edit may have been cut off
            var relay = progress is null ? null : new Progress<PkgBuildProgress>(value =>
                progress.Report(new Ps5DebugPackageProgress(value.Stage, value.Done, value.Total, value.Item)));
            Dictionary<uint, byte[]> replacements;

            using (PkgPackage package = PkgPackage.Open(source, passcode))
            {
                if (package.IsMetadataOnly || package.IsRetail || package.IsPatchImage) return false;
                PkgEntry? paramEntry = package.Entries.FirstOrDefault(entry => entry.Id == PkgEntryTable.ParamJson);
                if (paramEntry is null) return false;

                byte[] param = patchParam(package.ReadEntry(paramEntry));
                string? contentId = ParseContentId(param);
                if (contentId is not null && !contentId.Equals(package.ContentId, StringComparison.Ordinal)) return false;

                replacements = new Dictionary<uint, byte[]> { [PkgEntryTable.ParamJson] = param };
                foreach ((string name, byte[] data) in files)
                {
                    replacements[EntryOf(name)] = data;
                    if (!name.EndsWith(".png", StringComparison.Ordinal)) continue;
                    try { replacements[EntryOf(Path.ChangeExtension(name, ".dds"))] = Ps5DdsEncoder.EncodePng(data); }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
                    {
                        throw new InvalidDataException($"The picture for {name} is not one Packwright can read.", ex);
                    }
                }

                if (!direct)
                try
                {
                    PkgRepackager.ReplaceEntries(package, staging, replacements, Ps5BuildKeys.Current, passcode, null, relay, cancellationToken);
                }
                catch
                {
                    try { if (File.Exists(staging)) File.Delete(staging); } catch (IOException) { }
                    throw;
                }
            }

            if (direct)
            {
                PkgRepackager.ReplaceEntriesInPlace(source, replacements, Ps5BuildKeys.Current, passcode, relay, cancellationToken);
                return true;
            }

            // the source is closed now: swap the new file in
            try
            {
                if (inPlace) File.Move(staging, target, overwrite: true);
                else
                {
                    if (File.Exists(target)) throw new IOException("The output already exists: " + target);
                    File.Move(staging, target);
                }
            }
            catch
            {
                try { if (File.Exists(staging)) File.Delete(staging); } catch (IOException) { }
                throw;
            }
            return true;
        }, cancellationToken);

    /// <summary>
    /// Puts a package back as it was when a direct edit of it was cut off (the program or the computer stopped). Returns
    /// false when there was nothing to put back.
    /// </summary>
    public static bool RecoverInterruptedEdit(string packagePath) => PkgRepackager.Recover(packagePath);

    private static uint EntryOf(string name) =>
        PkgEntryTable.IdOf(name) ?? throw new ArgumentException($"A package does not keep {name} with its metadata.", nameof(name));

    private static string? ParseContentId(byte[] param)
    {
        try { return JsonNode.Parse(param)?["contentId"]?.GetValue<string>(); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return null; }
    }
}
