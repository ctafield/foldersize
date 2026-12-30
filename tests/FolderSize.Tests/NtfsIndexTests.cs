using System.Buffers.Binary;
using System.IO;
using System.Text;
using FolderSize.Core;

namespace FolderSize.Tests;

public sealed class NtfsIndexTests
{
    private const int Root = 5, Folder = 20, File = 21, Extension = 22;

    [Fact]
    public void BuildsTreeFromNamesLengthsAndExtensionRecords()
    {
        var modified = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var result = Build(
            Record(Root, true, 0, Name(Root, ".")),
            Record(Folder, true, 0, Name(Root, "folder")),
            // The second name is a hard link; the 8.3 name must not be counted as another file.
            Record(File, false, 0, Times(modified), Name(Folder, "long name.txt"), Name(Folder, "LONGNA~1.TXT", 2), Name(Root, "link")),
            Record(Extension, false, Reference(File), Data(5_000_000_000)),
            Record(23, false, 0, Name(Root, "small"), SmallData(7)));

        Assert.Equal(3, result.FileCount);
        Assert.Equal(10_000_000_007, result.Root.Size);
        Assert.Equal(["folder", "link", "small"], result.Root.Children.Select(node => node.Name));
        var file = Assert.Single(result.Root.Children[0].Children);
        Assert.Equal("long name.txt", file.Name);
        Assert.Equal(5_000_000_000, file.Size);
        Assert.Equal(modified, file.LastWriteUtc);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void SkipsLinksSystemFilesAndReusedParents()
    {
        var result = Build(
            Record(Root, true, 0, Name(Root, ".")),
            Record(0, false, 0, Name(Root, "$MFT"), SmallData(9)),
            Record(Folder, true, 0, Name(Root, "junction"), Attribute(0xC0, BitConverter.GetBytes(0xA0000003))),
            Record(File, false, 0, Attribute(0x30, NameValue(Reference(Root, 99), "stale", 1)), SmallData(9)));

        Assert.Empty(result.Root.Children);
        Assert.Equal(@"X:\junction", Assert.Single(result.Issues).Path);
        Assert.True(result.Root.HasErrors);
    }

    [Fact]
    public void RejectsPartlyWrittenRecord()
    {
        var record = Record(File, false, 0, SmallData(1));
        record[1023] ^= 0xFF;
        Assert.False(new NtfsIndex(24).TryAdd(File, record, applyFixups: true, []));
    }

    [Fact]
    public void DecodesFragmentedRunsWithBackwardsOffset()
    {
        var runs = new List<NtfsIndexReader.Run>();
        NtfsIndexReader.DecodeRuns([0x21, 0x10, 0x00, 0x01, 0x11, 0x08, 0xF0, 0x00], 2, 4096, runs);
        Assert.Equal([new(2 * 4096, 16 * 4096, 256 * 4096), new(18 * 4096, 8 * 4096, 240 * 4096)], runs);
    }

    [Fact]
    public void ElevatedIndexMatchesFolderScanImmediatelyAfterChanges()
    {
        if (!Environment.IsPrivilegedProcess) return;
        using var folder = new TestFolder();
        for (var index = 0; index < 300; index++) folder.Write($@"{index % 7}\{index}", new string('x', index * 10));
        System.IO.File.Delete(Path.Combine(folder.Root, "0", "0"));
        System.IO.File.Move(Path.Combine(folder.Root, "1", "1"), Path.Combine(folder.Root, "2", "moved"));

        var indexed = NtfsIndexReader.TryScan(folder.Root, null, default);
        if (new DriveInfo(Path.GetPathRoot(folder.Root)!).DriveFormat != "NTFS")
        {
            Assert.Null(indexed);
            return;
        }
        Assert.NotNull(indexed);
        Assert.Equal(Describe(new FolderScanner().Scan(folder.Root, true)), Describe(indexed));
    }

    private static string[] Describe(ScanResult scan) =>
        scan.Root.Files().Select(file => $"{file.FullPath}|{file.Size}|{file.LastWriteUtc:O}").Order().ToArray();

    private static ScanResult Build(params byte[][] records)
    {
        var index = new NtfsIndex(24);
        var links = new List<NtfsIndex.Link>();
        foreach (var record in records)
            Assert.True(index.TryAdd((int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x2C)), record, true, links));
        return index.Build(@"X:\", Reference(Root), [links], _ => FileAttributes.Normal, default);
    }

    private static ulong Reference(int number, ushort sequence = 1) => (uint)number | ((ulong)sequence << 48);

    private static byte[] Record(int number, bool directory, ulong baseReference, params byte[][] attributes)
    {
        var record = new byte[1024];
        "FILE"u8.CopyTo(record);
        BitConverter.TryWriteBytes(record.AsSpan(4), (ushort)0x30);
        BitConverter.TryWriteBytes(record.AsSpan(6), (ushort)3);
        BitConverter.TryWriteBytes(record.AsSpan(0x10), (ushort)1);
        BitConverter.TryWriteBytes(record.AsSpan(0x14), (ushort)0x38);
        BitConverter.TryWriteBytes(record.AsSpan(0x16), (ushort)(directory ? 3 : 1));
        BitConverter.TryWriteBytes(record.AsSpan(0x20), baseReference);
        BitConverter.TryWriteBytes(record.AsSpan(0x2C), number);
        var offset = 0x38;
        foreach (var attribute in attributes)
        {
            attribute.CopyTo(record, offset);
            offset += attribute.Length;
        }
        BitConverter.TryWriteBytes(record.AsSpan(offset), uint.MaxValue);
        BitConverter.TryWriteBytes(record.AsSpan(0x30), (ushort)0xABCD);
        for (var block = 1; block <= 2; block++)
        {
            record.AsSpan(block * 512 - 2, 2).CopyTo(record.AsSpan(0x30 + block * 2));
            BitConverter.TryWriteBytes(record.AsSpan(block * 512 - 2), (ushort)0xABCD);
        }
        return record;
    }

    private static byte[] Attribute(uint type, byte[] value)
    {
        var data = new byte[(0x18 + value.Length + 7) & ~7];
        BitConverter.TryWriteBytes(data, type);
        BitConverter.TryWriteBytes(data.AsSpan(4), data.Length);
        BitConverter.TryWriteBytes(data.AsSpan(0x10), value.Length);
        BitConverter.TryWriteBytes(data.AsSpan(0x14), (ushort)0x18);
        value.CopyTo(data, 0x18);
        return data;
    }

    private static byte[] Times(DateTime modified)
    {
        var value = new byte[0x30];
        BitConverter.TryWriteBytes(value.AsSpan(8), modified.ToFileTimeUtc());
        return Attribute(0x10, value);
    }

    private static byte[] Name(int parent, string name, byte kind = 1) =>
        Attribute(0x30, NameValue(Reference(parent), name, kind));

    private static byte[] NameValue(ulong parent, string name, byte kind)
    {
        var value = new byte[0x42 + name.Length * 2];
        BitConverter.TryWriteBytes(value, parent);
        value[0x40] = (byte)name.Length;
        value[0x41] = kind;
        Encoding.Unicode.GetBytes(name, value.AsSpan(0x42));
        return value;
    }

    private static byte[] SmallData(int length) => Attribute(0x80, new byte[length]);

    private static byte[] Data(long length)
    {
        var data = new byte[0x48];
        BitConverter.TryWriteBytes(data, 0x80u);
        BitConverter.TryWriteBytes(data.AsSpan(4), data.Length);
        data[8] = 1;
        BitConverter.TryWriteBytes(data.AsSpan(0x30), length);
        return data;
    }
}
