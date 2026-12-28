// Packwright.Pkg - changes entries of an existing metadata container and keeps everything else as it was.
//
// Packages come from several tools, and a console is picky about them. So nothing is rebuilt from our own idea of a
// container: the header fields, the order, flags and names of the entries, the version stamp and the set of general
// digests all stay as the original tool wrote them. Only the replaced entries, the offsets behind them and the digests
// that cover them change. Replacing nothing gives back the same container, byte for byte.
//
// The one part that cannot be made again without a value the user imports is the seal over the header (see PkgKeySet).
// Without that value the old seal is left in place; it only fits while the header is unchanged.
#nullable enable
using System.Buffers.Binary;
using System.Text;
using Packwright.Pkg.Reader;
using Packwright.Pkg.Util;

namespace Packwright.Pkg.Writer;

internal static class CntPatcher
{
    private const int RowSize = 32, HeaderSize = 0x1000, SealSize = PkgKeySet.ModulusLength;
    private const int BlockSize = 0x10000;

    private sealed class Item
    {
        public required byte[] Row;             // its line in the entry table
        public int OldOffset = -1, OldSize;     // where it was; -1 for a new entry
        public int Offset, Size;
        public byte[]? Data;                    // new plain bytes
        public uint Id => BinaryPrimitives.ReadUInt32BigEndian(Row);
        public bool Protected => (BinaryPrimitives.ReadUInt32BigEndian(Row.AsSpan(8)) & PkgEntryTable.Flags1Protected) != 0;
    }

    /// <param name="old">The whole original container.</param>
    /// <param name="replacements">New plain bytes by entry id. Ids the container lacks are added.</param>
    /// <param name="oldFih">The finalised-image header the container was made for.</param>
    /// <param name="fih">The one it must describe now.</param>
    /// <param name="upgradable">The DRM flag to write, or null to keep it.</param>
    public static byte[] Patch(PkgPackage source, byte[] old, IReadOnlyDictionary<uint, byte[]> replacements, byte[] oldFih, byte[] fih,
        bool? upgradable, PkgKeySet keys, string passcode, CancellationToken cancellationToken)
    {
        uint Old32(int at) => BinaryPrimitives.ReadUInt32BigEndian(old.AsSpan(at));
        int count = (int)Old32(0x10), tableOffset = (int)Old32(0x18);
        int systemCount = BinaryPrimitives.ReadUInt16BigEndian(old.AsSpan(0x14));

        // ---- the entry table, in its own order and in the order of the data -------------------------------------------
        var table = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            byte[] row = old.AsSpan(tableOffset + i * RowSize, RowSize).ToArray();
            var item = new Item
            {
                Row = row, OldOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(16)), OldSize = (int)BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(20)),
            };
            item.Size = item.OldSize;
            if (item.OldOffset < 0 || item.OldSize < 0 || (long)item.OldOffset + item.OldSize > old.Length)
                throw new InvalidDataException("The metadata container has an entry outside of it.");
            if (replacements.TryGetValue(item.Id, out byte[]? data)) { item.Data = data; item.Size = data.Length; }
            table.Add(item);
        }
        Item Find(uint id) => table.FirstOrDefault(item => item.Id == id) ?? throw new InvalidDataException($"The metadata container has no entry 0x{id:X4}.");
        Item names = Find(PkgEntryTable.EntryNames), metas = Find(PkgEntryTable.Metas), digests = Find(PkgEntryTable.Digests),
            general = Find(PkgEntryTable.GeneralDigests), entryKeys = Find(PkgEntryTable.EntryKeys), imageKey = Find(PkgEntryTable.ImageKey),
            imageDigests = Find(PkgEntryTable.ImageDigests);
        List<Item> stored = [.. table.OrderBy(item => item.OldOffset)];

        // ---- entries that are new to this package ---------------------------------------------------------------------
        byte[] nameTable = old.AsSpan(names.OldOffset, names.OldSize).ToArray();
        foreach (var (id, data) in replacements.OrderBy(pair => pair.Key))
        {
            if (table.Any(item => item.Id == id)) continue;
            byte[] row = new byte[RowSize];
            BinaryPrimitives.WriteUInt32BigEndian(row, id);
            if (PkgEntryTable.NameOf(id) is { Length: > 0 } name)
            {
                BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(4), (uint)nameTable.Length);     // added at the end: the other names stay where they are
                nameTable = [.. nameTable, .. Encoding.ASCII.GetBytes(name), 0];
            }
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(8), PkgEntryTable.Flags1(id));
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(12), PkgEntryTable.Flags2(id));
            var item = new Item { Row = row, Data = data, Size = data.Length };
            int at = table.FindIndex(other => other.Id > id);
            table.Insert(at < 0 ? table.Count : at, item);
            // The data goes where the original tools put it: behind the image digests, by id.
            at = stored.FindIndex(stored.IndexOf(imageDigests) + 1, other => other.Id > id);
            stored.Insert(at < 0 ? stored.Count : at, item);
        }
        int added = table.Count - count;
        names.Size = nameTable.Length;
        metas.Size = table.Count * RowSize;
        digests.Size = table.Count * RowSize;

        // ---- new offsets; a gap the original has before an entry stays ------------------------------------------------
        long end = stored[0].OldOffset;
        int oldEnd = stored[0].OldOffset;
        foreach (Item item in stored)
        {
            if (item.OldOffset >= 0)
            {
                end += Math.Max(0, item.OldOffset - oldEnd);
                oldEnd = Align(item.OldOffset + item.OldSize, 16);
            }
            item.Offset = checked((int)end);
            end = Align(checked((int)(end + item.Size)), 16);
            BinaryPrimitives.WriteUInt32BigEndian(item.Row.AsSpan(16), (uint)item.Offset);
            BinaryPrimitives.WriteUInt32BigEndian(item.Row.AsSpan(20), (uint)item.Size);
        }
        int size = Align(checked((int)end), BlockSize);
        if (Align(oldEnd, BlockSize) < old.Length) size = checked(size + old.Length - Align(oldEnd, BlockSize));

        // ---- the entries ------------------------------------------------------------------------------------------------
        byte[] result = new byte[size];
        old.AsSpan(0, stored[0].OldOffset).CopyTo(result);
        foreach (Item item in stored)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> target = result.AsSpan(item.Offset);
            if (item == names) { nameTable.CopyTo(target); continue; }
            if (item == metas || item == digests) continue;
            bool moved = item.OldOffset != item.Offset || item.OldSize != item.Size;
            if (item.Protected && (item.Data is not null || moved))
            {
                // Its key depends on its line in the table, so it has to be encrypted again.
                byte[] plain = item.Data ?? source.ReadEntry(source.Entries.First(e => e.Id == item.Id), passcode);
                CntBuilder.Protect(plain, item.Row, source.ContentId, passcode).CopyTo(target);
            }
            else if (item.Data is not null) item.Data.CopyTo(target);
            else old.AsSpan(item.OldOffset, Math.Min(Align(item.OldSize, 16), old.Length - item.OldOffset)).CopyTo(target);
        }
        for (int i = 0; i < table.Count; i++) table[i].Row.CopyTo(result, metas.Offset + i * RowSize);

        // ---- header fields that follow from the layout --------------------------------------------------------------
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at), value);
        void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(at), value);
        ulong Get64(int at) => BinaryPrimitives.ReadUInt64BigEndian(result.AsSpan(at));
        uint Moved(ulong offset) => offset == 0 ? 0 : (uint)(stored.FirstOrDefault(item => item.OldOffset >= 0 && (ulong)item.OldOffset == offset)
            ?? throw new NotSupportedException("The metadata container of this package has a layout Packwright does not know.")).Offset;
        U32(0x10, (uint)table.Count);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(0x16), (ushort)(BinaryPrimitives.ReadUInt16BigEndian(old.AsSpan(0x16)) + added));
        U32(0x18, (uint)metas.Offset);
        U32(0x1C, Old32(0x1C) + (uint)(2 * RowSize * added));
        ulong grown = (ulong)((long)size - old.Length);
        U64(0x28, Get64(0x28) + grown);
        U64(0x30, Moved(Get64(0x30)));
        U32(0x7C, (uint)(Old32(0x7C) + (long)grown));
        U64(0x428, Get64(0x428) + grown);
        U64(0x430, Get64(0x430) + grown);
        U64(0x4B8, Get64(0x4B8) + grown);
        U32(0x510, Moved(Old32(0x510)));
        U32(0x518, Moved(Old32(0x518)));
        if (!fih.AsSpan().SequenceEqual(oldFih)) Sha3.Hash(fih).CopyTo(result, 0x460);
        if (upgradable is { } flag)
        {
            U32(0x70, flag ? 0x10u : 0u);
            U32(0x78, flag ? Old32(0x78) | 0x08000000u : Old32(0x78) & ~0x08000000u);
            U32(0x9C, flag ? 1u : 0u);
        }

        // ---- general digests: the same set as before, with the ones that changed --------------------------------------
        uint set = BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(general.Offset + 0x1C));
        void Put(int slot, int bit, Func<byte[]> digest)
        {
            if ((set & (1u << bit)) != 0) digest().CopyTo(result, general.Offset + 0x20 + slot * 32);
        }
        byte[] Range(int offset, int length) => result.AsSpan(offset, length).ToArray();
        byte[] Plain(Item item) => item.Data ?? (item.Protected
            ? source.ReadEntry(source.Entries.First(e => e.Id == item.Id), passcode) : Range(item.Offset, item.Size));
        byte[] Joined(IEnumerable<Item> items) => Sha3.Hash([.. items.OrderBy(item => item.Id).SelectMany(item => Sha3.Hash(Plain(item)))]);
        Put(0, 1, () => Sha3.Hash([.. Range(0x40, 0x38), .. Range(0x440, 32), .. new byte[32]]));
        Put(2, 3, () => Sha3.Hash([.. Range(0, 0x40), .. Range(0x400, 0x80)]));
        if (replacements.Keys.Any(PkgSystemMedia.Contains)) Put(3, 4, () => Joined(table.Where(item => PkgSystemMedia.Contains(item.Id))));
        if (replacements.ContainsKey(PkgEntryTable.ParamJson)) Put(5, 6, () => Sha3.Hash(Plain(Find(PkgEntryTable.ParamJson))));
        if (replacements.Keys.Any(CntBuilder.IsPlayGo)) Put(6, 7, () => Joined(table.Where(item => CntBuilder.IsPlayGo(item.Id))));

        // ---- digest table: the stored bytes of every entry but the table itself ---------------------------------------
        int previous = 0;
        for (int i = 0; i < table.Count; i++)
        {
            Item item = table[i];
            int line = digests.Offset + i * RowSize, oldLine = item.OldOffset < 0 ? -1 : digests.OldOffset + previous++ * RowSize;
            bool same = item == digests || (item.OldOffset >= 0 && item.Data is null && item != names && item != metas && item != general &&
                                            !(item.Protected && (item.OldOffset != item.Offset || item.OldSize != item.Size)));
            if (same) old.AsSpan(oldLine, RowSize).CopyTo(result.AsSpan(line));
            else Sha3.Hash(Range(item.Offset, item.Protected ? Align(item.Size, 16) : item.Size)).CopyTo(result, line);
        }

        // ---- header digests and the seal --------------------------------------------------------------------------------
        byte[] keysPart = [.. Range(entryKeys.Offset, entryKeys.Size), .. Range(imageKey.Offset, imageKey.Size), .. Range(general.Offset, general.Size)];
        Sha3.Hash([.. keysPart, .. Range(metas.Offset, metas.Size), .. Range(digests.Offset, digests.Size)]).CopyTo(result, 0x100);
        Sha3.Hash([.. keysPart, .. Range(metas.Offset, systemCount * RowSize)]).CopyTo(result, 0x120);
        Sha3.Hash(Range(digests.Offset, digests.Size)).CopyTo(result, 0x140);
        int bodyOffset = (int)Get64(0x20);
        Sha3.Hash(Range(bodyOffset, (int)Get64(0x28))).CopyTo(result, 0x160);
        Sha3.Hash(Range(0, 0xFE0)).CopyTo(result, 0xFE0);
        if (keys.MetadataModulus is not null && !result.AsSpan(0, HeaderSize).SequenceEqual(old.AsSpan(0, HeaderSize)))
            CntBuilder.Wrap(keys.MetadataModulus, Sha3.Hash(Range(0, HeaderSize))).AsSpan(0, SealSize).CopyTo(result.AsSpan(HeaderSize));
        return result;
    }

    private static int Align(int value, int alignment) => checked(value + alignment - 1) / alignment * alignment;
}
