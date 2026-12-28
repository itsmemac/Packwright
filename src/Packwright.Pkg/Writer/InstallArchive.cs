// Packwright.Pkg - replaces members of the install metadata archive (the zip at the end of a package) and copies every
// other byte of it. The archive holds tables only the original tool can write, so it is never built anew for an edit.
#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Packwright.Pkg.Writer;

internal static class InstallArchive
{
    private const uint LocalMagic = 0x04034B50, CentralMagic = 0x02014B50, EndMagic = 0x06054B50;

    /// <summary>The bytes of the member with this file name (without its folder), or null.</summary>
    public static byte[]? Read(byte[] archive, string fileName)
    {
        using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.FirstOrDefault(entry => entry.Name == fileName) is not { } member) return null;
        using Stream stream = member.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>Returns the archive with the named members (file names without their folder) replaced. Members it lacks are not added.</summary>
    public static byte[] Replace(byte[] archive, IReadOnlyDictionary<string, byte[]> members)
    {
        ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(at));
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(at));
        static NotSupportedException Unknown() => new("The install data at the end of this package has a form Packwright does not know, so the package cannot be edited.");

        int end = archive.Length - 22;
        while (end >= 0 && U32(end) != EndMagic) end--;
        if (end < 0) throw Unknown();
        int count = U16(end + 10);
        uint directory = U32(end + 16);
        if (count == 0xFFFF || directory >= (uint)end) throw Unknown();

        var records = new List<(int At, int Length, int Local, string Name)>();
        int at = (int)directory;
        for (int i = 0; i < count; i++)
        {
            if (at + 46 > end || U32(at) != CentralMagic) throw Unknown();
            int length = 46 + U16(at + 28) + U16(at + 30) + U16(at + 32);
            uint local = U32(at + 42);
            if (local >= directory || U32((int)local) != LocalMagic) throw Unknown();
            string name = Encoding.UTF8.GetString(archive, at + 46, U16(at + 28));
            records.Add((at, length, (int)local, name[(name.LastIndexOf('/') + 1)..]));
            at += length;
        }

        // Everything from one local header to the next belongs to that member.
        int[] starts = [.. records.Select(record => record.Local).Order(), (int)directory];
        if (starts[0] != 0) throw Unknown();
        var output = new MemoryStream(archive.Length + members.Values.Sum(data => data.Length));
        var changed = new Dictionary<int, (uint Offset, byte[]? Data, uint Crc)>();
        for (int i = 0; i + 1 < starts.Length; i++)
        {
            int start = starts[i];
            var record = records.First(r => r.Local == start);
            uint offset = (uint)output.Position;
            if (!members.TryGetValue(record.Name, out byte[]? data))
            {
                output.Write(archive, start, starts[i + 1] - start);
                changed[record.At] = (offset, null, 0);
                continue;
            }
            // Stored without compression, and with its sizes in the header rather than behind the data.
            if (U16(start + 8) != 0 || (U16(start + 6) & 8) != 0) throw Unknown();
            uint crc = Crc32(data);
            byte[] head = archive.AsSpan(start, 30 + U16(start + 26) + U16(start + 28)).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(18), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(22), (uint)data.Length);
            output.Write(head);
            output.Write(data);
            changed[record.At] = (offset, data, crc);
        }

        uint newDirectory = (uint)output.Position;
        foreach (var record in records)
        {
            byte[] line = archive.AsSpan(record.At, record.Length).ToArray();
            var (offset, data, crc) = changed[record.At];
            if (data is not null)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(16), crc);
                BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(20), (uint)data.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(24), (uint)data.Length);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(line.AsSpan(42), offset);
            output.Write(line);
        }
        byte[] tail = archive.AsSpan(end).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(16), newDirectory);
        output.Write(archive, at, end - at);
        output.Write(tail);
        return output.ToArray();
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        Span<uint> table = stackalloc uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[(int)i] = c;
        }
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data) crc = (crc >> 8) ^ table[(int)((crc ^ b) & 0xFF)];
        return ~crc;
    }
}
