using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FolderSize.Core;

/// <summary>
/// Holds the metadata from NTFS file records and builds a scan tree from it.
/// Different records can be added concurrently.
/// </summary>
internal sealed class NtfsIndex(int recordCount)
{
    internal readonly record struct Link(int Parent, ushort ParentSequence, int Record, ushort Sequence, string Name);

    private const int FirstUserRecord = 16;
    private const int FixupStride = 512;
    private const uint NonResidentTag = 1;
    private const uint SymbolicLinkTag = 0xA000000C, MountPointTag = 0xA0000003, CompressedFileTag = 0x80000017;

    [Flags]
    private enum State : byte { None = 0, InUse = 1, Directory = 2 }

    private readonly State[] states = new State[recordCount];
    private readonly ushort[] sequences = new ushort[recordCount];
    private readonly long[] modified = new long[recordCount];
    private readonly uint[] reparseTags = new uint[recordCount];
    // Zero means no length was found; otherwise this is the length plus one.
    private readonly long[] lengths = new long[recordCount];

    /// <returns>False when the record is damaged or was changing while it was read.</returns>
    public bool TryAdd(int number, Span<byte> record, bool applyFixups, List<Link> links)
    {
        if (applyFixups)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(record);
            if (signature == 0) return true;
            if (!TryApplyFixups(record)) return false;
        }
        if (!record.StartsWith("FILE"u8)) return false;
        var flags = U16(record, 0x16);
        if ((flags & 1) == 0) return true;
        if (U16(record, 4) >= 0x30 && U32(record, 0x2C) != (uint)number) return false;

        var sequence = U16(record, 0x10);
        var baseReference = U64(record, 0x20);
        var owner = number;
        var ownerSequence = sequence;
        if (baseReference == 0)
        {
            sequences[number] = sequence;
            states[number] = State.InUse | ((flags & 2) != 0 ? State.Directory : State.None);
        }
        else
        {
            // Large or fragmented files keep some attributes in extension records.
            var baseNumber = RecordNumber(baseReference);
            if (baseNumber >= recordCount) return true; // Created after the read began.
            owner = (int)baseNumber;
            ownerSequence = Sequence(baseReference);
        }

        foreach (var attribute in new AttributeReader(record))
        {
            switch (attribute.Type)
            {
                case 0x10 when attribute.IsResident:
                    modified[owner] = I64(attribute.Value, 8);
                    break;
                case 0x30 when attribute.IsResident && attribute.Value[0x41] != 2: // Skip DOS-only 8.3 names.
                    var parent = U64(attribute.Value, 0);
                    if (RecordNumber(parent) >= recordCount) break; // Moved to a folder created after the read began.
                    var name = new string(MemoryMarshal.Cast<byte, char>(
                        attribute.Value.Slice(0x42, attribute.Value[0x40] * 2)));
                    links.Add(new((int)RecordNumber(parent), Sequence(parent), owner, ownerSequence, name));
                    break;
                case 0x80 when attribute.IsUnnamed && attribute.IsResident:
                    lengths[owner] = attribute.Value.Length + 1L;
                    break;
                case 0x80 when attribute.IsUnnamed && attribute.StartCluster == 0:
                    lengths[owner] = attribute.Length + 1;
                    break;
                case 0xC0:
                    reparseTags[owner] = attribute.IsResident ? U32(attribute.Value, 0) : NonResidentTag;
                    break;
            }
        }
        return true;
    }

    public ScanResult Build(string path, ulong rootReference, IReadOnlyList<List<Link>> linkGroups,
        Func<string, FileAttributes> getListedAttributes, CancellationToken token)
    {
        var rootNumber = RecordNumber(rootReference);
        if (rootNumber >= recordCount || states[rootNumber] != (State.InUse | State.Directory) ||
            sequences[rootNumber] != Sequence(rootReference))
            throw new IOException("The folder was not found in the NTFS file index.");

        var links = linkGroups.SelectMany(group => group).ToArray();
        var first = new int[recordCount];
        var next = new int[links.Length];
        Array.Fill(first, -1);
        for (var index = links.Length - 1; index >= 0; index--)
        {
            var link = links[index];
            if (link.Record < FirstUserRecord || link.Record == link.Parent ||
                states[link.Record] == State.None || sequences[link.Record] != link.Sequence ||
                sequences[link.Parent] != link.ParentSequence) continue;
            next[index] = first[link.Parent];
            first[link.Parent] = index;
        }

        var root = new ScanNode(path, null, true);
        var folders = new List<ScanNode>();
        var issues = new List<FileIssue>();
        var visited = new bool[recordCount];
        var pending = new Stack<(ScanNode Node, int Record)>();
        pending.Push((root, (int)rootNumber));
        visited[rootNumber] = true;
        long count = 0;
        while (pending.TryPop(out var work))
        {
            token.ThrowIfCancellationRequested();
            var folder = work.Node;
            folder.IsScanned = true;
            folders.Add(folder);
            for (var index = first[work.Record]; index >= 0; index = next[index])
            {
                var link = links[index];
                var isDirectory = (states[link.Record] & State.Directory) != 0;
                var child = new ScanNode(link.Name, folder, isDirectory)
                {
                    LastWriteUtc = ToDateTime(modified[link.Record]),
                    IsScanned = !isDirectory
                };
                try
                {
                    if (reparseTags[link.Record] is var tag and not 0 && IsVisibleLink(tag, child, getListedAttributes))
                    {
                        issues.Add(new(child.FullPath, "Skipped junction or symbolic link."));
                        folder.HasErrors = true;
                        continue;
                    }
                    if (!isDirectory)
                        child.Size = lengths[link.Record] is var length and > 0
                            ? length - 1 : new FileInfo(child.FullPath).Length;
                }
                catch (Exception ex) when (FileErrors.IsExpected(ex))
                {
                    issues.Add(new(child.FullPath, ex.Message));
                    folder.HasErrors = true;
                    continue;
                }
                if (isDirectory)
                {
                    // A folder moved during the read could otherwise appear twice.
                    if (visited[link.Record]) continue;
                    visited[link.Record] = true;
                    pending.Push((child, link.Record));
                }
                else count++;
                folder.Children.Add(child);
            }
        }
        FolderScanner.AddTotals(folders, token);
        return new(root, count, issues);
    }

    // Windows hides some reparse points from normal folder listings. Compressed system files are always
    // hidden, but cloud files vary by item, so ask Windows about each one to match a folder scan.
    private static bool IsVisibleLink(uint tag, ScanNode node, Func<string, FileAttributes> getListedAttributes) => tag switch
    {
        SymbolicLinkTag or MountPointTag => true,
        CompressedFileTag => false,
        _ => (getListedAttributes(node.FullPath) & FileAttributes.ReparsePoint) != 0
    };

    private static DateTime ToDateTime(long fileTime) =>
        DateTime.FromFileTimeUtc(Math.Clamp(fileTime, 0, DateTime.MaxValue.ToFileTimeUtc()));

    // NTFS replaces the last two bytes of each 512-byte block with a check value to expose partial writes.
    private static bool TryApplyFixups(Span<byte> record)
    {
        int offset = U16(record, 4), blocks = U16(record, 6) - 1;
        if (blocks != record.Length / FixupStride || offset + (blocks + 1) * 2 > record.Length) return false;
        var check = U16(record, offset);
        for (var block = 0; block < blocks; block++)
        {
            var end = (block + 1) * FixupStride - 2;
            if (U16(record, end) != check) return false;
            record.Slice(offset + (block + 1) * 2, 2).CopyTo(record[end..]);
        }
        return true;
    }

    internal static long RecordNumber(ulong reference) => (long)(reference & 0xFFFFFFFFFFFF);
    private static ushort Sequence(ulong reference) => (ushort)(reference >> 48);
    internal static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    internal static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    internal static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    internal static long I64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data[offset..]);

    internal readonly ref struct Attribute(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        public uint Type => U32(data, 0);
        public bool IsResident => data[8] == 0;
        public bool IsUnnamed => data[9] == 0;
        public ReadOnlySpan<byte> Value => data.Slice(U16(data, 0x14), checked((int)U32(data, 0x10)));
        public long StartCluster => I64(data, 0x10);
        public long Length => I64(data, 0x30);
        public ReadOnlySpan<byte> Runs => data[U16(data, 0x20)..];
    }

    internal ref struct AttributeReader(ReadOnlySpan<byte> record)
    {
        private readonly ReadOnlySpan<byte> record = record;
        private int offset = U16(record, 0x14);
        private int length = 0;

        public readonly AttributeReader GetEnumerator() => this;
        public readonly Attribute Current => new(record.Slice(offset, length));

        public bool MoveNext()
        {
            offset += length;
            if (U32(record, offset) == uint.MaxValue) return false;
            length = checked((int)U32(record, offset + 4));
            if (length < 0x18 || length > record.Length - offset)
                throw new IOException("The NTFS file index contains an invalid record.");
            return true;
        }
    }
}
