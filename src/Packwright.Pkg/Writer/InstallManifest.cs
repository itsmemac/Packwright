// Packwright.Pkg - keeps the manifest in the install archive (pfsimage.xml) in step with an edited package.
//
// Some packages carry this file. It repeats the sizes and digests of the metadata container, the place of every entry, and
// the title and versions of param.json. A value is only changed when it described the original package correctly; whatever
// Packwright does not know, or finds to be different already, stays as it is.
#nullable enable
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Packwright.Pkg.Writer;

internal static partial class InstallManifest
{
    public const string FileName = "pfsimage.xml";

    /// <summary>What the manifest says about a package, read from the package itself.</summary>
    internal sealed class Facts
    {
        public Dictionary<string, byte[]> Digests { get; } = [];
        public Dictionary<string, long> Numbers { get; } = [];
        public Dictionary<string, string> Texts { get; } = [];
        public List<(uint Id, uint Offset, uint Size)> Entries { get; } = [];
    }

    /// <param name="container">The whole metadata container.</param>
    /// <param name="containerStart">Where it is in the package.</param>
    public static Facts Read(byte[] container, long containerStart)
    {
        var facts = new Facts();
        uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(container.AsSpan(at));
        byte[] Digest(int at) => container.AsSpan(at, 32).ToArray();
        int count = (int)U32(0x10), table = (int)U32(0x18);
        for (int row = table; row < table + count * 32; row += 32)
        {
            uint id = U32(row), offset = U32(row + 16), size = U32(row + 20);
            facts.Entries.Add((id, offset, size));
            if (id == PkgEntryTable.GeneralDigests)
            {
                uint set = U32((int)offset + 0x1C);
                foreach ((string name, int slot) in new[] { ("content-digest", 0), ("game-digest", 1), ("header-digest", 2), ("system-digest", 3), ("param-digest", 5) })
                    if ((set & (2u << slot)) != 0) facts.Digests[name] = Digest((int)offset + 0x20 + slot * 32);
            }
            if (id == PkgEntryTable.ImageDigests) facts.Numbers["mandatory-size"] = offset;
            if (id == PkgEntryTable.ParamJson && (U32(row + 8) & PkgEntryTable.Flags1Protected) == 0)
                ReadParam(container.AsMemory((int)offset, (int)size), facts.Texts);
        }
        facts.Digests["package-digest"] = Digest(0xFE0);
        facts.Digests["body-digest"] = Digest(0x160);
        facts.Digests["sblock-digest"] = Digest(0x440);
        facts.Digests["fixed-info-digest"] = Digest(0x460);
        facts.Numbers["package-size"] = facts.Numbers["mount-image-size"] = containerStart + container.Length;
        facts.Numbers["container-size"] = facts.Numbers["supplemental-offset"] = container.Length;
        facts.Numbers["body-offset"] = (long)BinaryPrimitives.ReadUInt64BigEndian(container.AsSpan(0x20));
        facts.Numbers["body-size"] = (long)BinaryPrimitives.ReadUInt64BigEndian(container.AsSpan(0x28));
        return facts;
    }

    private static void ReadParam(ReadOnlyMemory<byte> bytes, Dictionary<string, string> texts)
    {
        try
        {
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement root = document.RootElement;
            string? Text(JsonElement from, string name) =>
                from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            foreach (string name in new[] { "contentVersion", "masterVersion", "requiredSystemSoftwareVersion" })
                if (Text(root, name) is { } value) texts[name] = value;
            if (texts.TryGetValue("requiredSystemSoftwareVersion", out string? firmware) && firmware.Length == 18)
                texts["required-system-version"] = $"{firmware[2..4]}.{firmware[4..7]}.{firmware[7..10]}.{firmware[10..]}";
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("localizedParameters", out JsonElement languages) &&
                Text(languages, "defaultLanguage") is { } language && languages.TryGetProperty(language, out JsonElement names) &&
                Text(names, "titleName") is { } title) texts["titleName"] = title;
        }
        catch (JsonException) { }       // no texts to compare then
    }

    /// <summary>Returns the manifest with every value that described <paramref name="old"/> changed to what describes <paramref name="now"/>.</summary>
    public static byte[] Update(byte[] manifest, Facts old, Facts now)
    {
        string text = Encoding.UTF8.GetString(manifest);
        if (!Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(manifest)) return manifest;
        string Change(string part)
        {
            foreach (var (name, digest) in old.Digests)
                if (now.Digests.TryGetValue(name, out byte[]? value))
                    part = Element(name).Replace(part, match => SameDigest(match.Groups[2].Value, digest)
                        ? match.Groups[1].Value + WithDigest(match.Groups[2].Value, value) + match.Groups[3].Value : match.Value);
            foreach (var (name, number) in old.Numbers)
                if (now.Numbers.TryGetValue(name, out long value))
                    part = Element(name).Replace(part, match => Number(match.Groups[2].Value) == number
                        ? match.Groups[1].Value + WithNumber(match.Groups[2].Value, value) + match.Groups[3].Value : match.Value);
            foreach (var (name, was) in old.Texts)
                if (now.Texts.TryGetValue(name, out string? value) && value != was)
                    part = Element(name).Replace(part, match => WebUtility.HtmlDecode(match.Groups[2].Value) == was
                        ? match.Groups[1].Value + Escape(value) + match.Groups[3].Value : match.Value);
            if (old.Texts.TryGetValue("contentVersion", out string? version) && now.Texts.TryGetValue("contentVersion", out string? newVersion))
                part = ConfigVersion().Replace(part, match => match.Groups[2].Value == version
                    ? match.Groups[1].Value + Escape(newVersion) + match.Groups[3].Value : match.Value);
            return EntryBlock().Replace(part, match => Entries(match, old, now));
        }

        // What follows describes the game image, which an edit does not touch.
        int end = text.IndexOf("<chunkinfo", StringComparison.Ordinal);
        if (end < 0) end = text.IndexOf("<pfs-image ", StringComparison.Ordinal);
        if (end < 0) end = text.Length;
        return Encoding.UTF8.GetBytes(Change(text[..end]) + text[end..]);
    }

    /// <summary>The values of the manifest that do not describe the package, by name. Used by the tests.</summary>
    public static IReadOnlyList<string> Wrong(byte[] manifest, Facts facts)
    {
        string text = Encoding.UTF8.GetString(manifest);
        var wrong = new List<string>();
        void Check(string name, Func<string, bool> good)
        {
            foreach (Match match in Element(name).Matches(text)) if (!good(match.Groups[2].Value)) wrong.Add(name);
        }
        foreach (var (name, digest) in facts.Digests) Check(name, value => SameDigest(value, digest));
        foreach (var (name, number) in facts.Numbers) Check(name, value => Number(value) == number);
        foreach (var (name, was) in facts.Texts) Check(name, value => WebUtility.HtmlDecode(value) == was);
        if (facts.Texts.TryGetValue("contentVersion", out string? version) && ConfigVersion().Match(text) is { Success: true } config && config.Groups[2].Value != version)
            wrong.Add("config version");
        if (EntryBlock().Match(text) is { Success: true } block)
        {
            MatchCollection lines = EntryLine().Matches(block.Value);
            if (Number(block.Groups[2].Value) != lines.Count || lines.Count != facts.Entries.Count(entry => !PkgEntryTable.IsSystem(entry.Id))) wrong.Add("number of entries");
            foreach (Match line in lines)
                if (!facts.Entries.Any(entry => entry.Offset == Number(line.Groups[2].Value) && entry.Size == Number(line.Groups[4].Value))) wrong.Add("entry" + line.Groups[5].Value);
        }
        return wrong;
    }

    private static string Entries(Match block, Facts old, Facts now)
    {
        var added = new Queue<(uint Id, uint Offset, uint Size)>(now.Entries.Where(entry => old.Entries.All(other => other.Id != entry.Id)).OrderBy(entry => entry.Offset));
        int count = added.Count;
        string Added(uint before, string sample, Match line)
        {
            var lines = new StringBuilder();
            while (added.Count > 0 && added.Peek().Offset < before)
            {
                var entry = added.Dequeue();
                lines.Append(line.Groups[1].Value).Append(WithNumber(line.Groups[2].Value, entry.Offset)).Append(line.Groups[3].Value)
                    .Append(WithNumber(line.Groups[4].Value, entry.Size)).Append("\" name=\"").Append(Escape(PkgEntryTable.NameOf(entry.Id) ?? string.Empty)).Append("\"/>");
            }
            return lines + sample;
        }
        Match? last = null;
        string body = EntryLine().Replace(block.Groups[4].Value, line =>
        {
            last = line;
            long offset = Number(line.Groups[2].Value), size = Number(line.Groups[4].Value);
            uint id = old.Entries.FirstOrDefault(entry => entry.Offset == offset && entry.Size == size).Id;
            var moved = now.Entries.FirstOrDefault(entry => id != 0 && entry.Id == id);
            if (moved.Id == 0) return line.Value;
            return Added(moved.Offset, line.Groups[1].Value + WithNumber(line.Groups[2].Value, moved.Offset) + line.Groups[3].Value +
                WithNumber(line.Groups[4].Value, moved.Size) + line.Groups[5].Value, line);
        });
        if (last is null) return block.Value;
        if (added.Count > 0) body = body.Insert(body.LastIndexOf("/>", StringComparison.Ordinal) + 2, Added(uint.MaxValue, string.Empty, last));
        return block.Groups[1].Value + WithNumber(block.Groups[2].Value, Number(block.Groups[2].Value) + count) + block.Groups[3].Value + body + block.Groups[5].Value;
    }

    private static Regex Element(string name) => new($"(<{Regex.Escape(name)}>)([^<]*)(</{Regex.Escape(name)}>)", RegexOptions.CultureInvariant);

    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static long Number(string text)
    {
        text = text.Trim();
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return long.TryParse(hex ? text[2..] : text, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : -1;
    }

    // The same notation as before: decimal, or hexadecimal with as many digits.
    private static string WithNumber(string old, long value) => !old.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? value.ToString(CultureInfo.InvariantCulture)
        : "0x" + value.ToString("x" + (old.Trim().Length - 2), CultureInfo.InvariantCulture);

    private static bool SameDigest(string text, byte[] digest)
    {
        MatchCollection bytes = HexByte().Matches(text);
        return bytes.Count == digest.Length && bytes.Select(match => Convert.ToByte(match.Value[2..], 16)).SequenceEqual(digest);
    }

    private static string WithDigest(string text, byte[] digest)
    {
        int next = 0;
        return HexByte().Replace(text, _ => $"0x{digest[next++]:x2}");
    }

    [GeneratedRegex("0x[0-9a-fA-F]{2}")] private static partial Regex HexByte();
    [GeneratedRegex("(<config version=\")([^\"]*)(\")")] private static partial Regex ConfigVersion();
    [GeneratedRegex("(<entries [^>]*num=\")([0-9]+)(\"[^>]*>)(.*?)(</entries>)", RegexOptions.Singleline)] private static partial Regex EntryBlock();
    [GeneratedRegex("(\\s*<entry offset=\")([^\"]*)(\" size=\")([^\"]*)(\"[^>]*>)")] private static partial Regex EntryLine();
}
