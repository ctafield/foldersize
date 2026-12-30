using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Core;

/// <summary>Reads the NTFS file index (the master file table) from a volume. Never writes to the volume.</summary>
[SupportedOSPlatform("windows")]
internal sealed class NtfsIndexReader : IDisposable
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private const int BufferAlignment = 4096;

    internal readonly record struct Run(long Start, long Length, long VolumeOffset);

    private readonly SafeFileHandle volume;
    private readonly int recordSize, clusterSize;
    private readonly long indexLength;

    private NtfsIndexReader(string volumePath)
    {
        volume = Open(volumePath, GenericRead, 0);
        try
        {
            var data = new byte[96];
            Control(GetNtfsVolumeData, [], data);
            clusterSize = checked((int)NtfsIndex.U32(data, 44));
            recordSize = checked((int)NtfsIndex.U32(data, 48));
            indexLength = NtfsIndex.I64(data, 56);
            if (clusterSize <= 0 || recordSize < 1024 || ChunkSize % recordSize != 0 ||
                indexLength <= 0 || indexLength / recordSize > Array.MaxLength)
                throw new IOException("The NTFS volume layout is not supported.");
        }
        catch
        {
            volume.Dispose();
            throw;
        }
    }

    public void Dispose() => volume.Dispose();

    /// <returns>Null when the index cannot be read, so the caller can read folders instead.</returns>
    public static ScanResult? TryScan(string path, IProgress<WorkProgress>? progress, CancellationToken token)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            var (volumePath, reference) = Locate(path);
            using var reader = new NtfsIndexReader(volumePath);
            return reader.Read(path, reference, progress, token);
        }
        catch (Exception ex) when (IsReadFailure(ex) ||
            (ex is AggregateException group && group.InnerExceptions.All(IsReadFailure)))
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    // Unexpected on-disk data can also surface as an out-of-range slice or an overflow.
    private static bool IsReadFailure(Exception ex) =>
        FileErrors.IsExpected(ex) || ex is ArgumentException or IndexOutOfRangeException or OverflowException;

    private ScanResult Read(string path, ulong rootReference, IProgress<WorkProgress>? progress, CancellationToken token)
    {
        var runs = FindIndexRuns();
        var recordCount = checked((int)(indexLength / recordSize));
        var index = new NtfsIndex(recordCount);
        var chunks = checked((int)((indexLength + ChunkSize - 1) / ChunkSize));
        var links = new List<NtfsIndex.Link>[chunks];
        var gate = new object();
        var timer = Stopwatch.StartNew();
        long entriesRead = 0, bytesRead = 0;
        progress?.Report(new(0, 0, "Reading NTFS file index"));
        Parallel.For(0, chunks, new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8)
        }, () => GC.AllocateUninitializedArray<byte>(ChunkSize + BufferAlignment, pinned: true), (chunk, _, buffer) =>
        {
            token.ThrowIfCancellationRequested();
            var start = (long)chunk * ChunkSize;
            var data = Align(buffer)[..(int)Math.Min(ChunkSize, indexLength - start)];
            ReadRuns(runs, start, data);
            var found = links[chunk] = [];
            for (var offset = 0; offset + recordSize <= data.Length; offset += recordSize)
            {
                var number = (int)((start + offset) / recordSize);
                if (index.TryAdd(number, data.Slice(offset, recordSize), applyFixups: true, found)) continue;
                // The record was probably changing; ask NTFS for its current contents.
                if (GetRecord(number) is { } current && !index.TryAdd(number, current, applyFixups: false, found))
                    throw new IOException("The NTFS file index contains an unreadable record.");
            }
            if (progress is not null)
            {
                lock (gate)
                {
                    entriesRead += found.Count;
                    bytesRead += data.Length;
                    if (timer.ElapsedMilliseconds >= 100)
                    {
                        progress.Report(new(entriesRead, bytesRead, "Reading NTFS file index"));
                        timer.Restart();
                    }
                }
            }
            return buffer;
        }, _ => { });
        return index.Build(path, rootReference, links, GetListedAttributes, token);
    }

    private List<Run> FindIndexRuns()
    {
        var record = GetRecord(0) ?? throw new IOException("The NTFS file index could not be located.");
        var runs = new List<Run>();
        var extensions = new HashSet<long>();
        AddDataRuns(record, runs);
        foreach (var attribute in new NtfsIndex.AttributeReader(record))
        {
            if (attribute.Type != 0x20) continue;
            ReadOnlySpan<byte> list;
            if (attribute.IsResident) list = attribute.Value;
            else
            {
                var listRuns = new List<Run>();
                DecodeRuns(attribute.Runs, attribute.StartCluster, clusterSize, listRuns);
                var length = checked((int)attribute.Length);
                var clusters = (int)Math.Min(listRuns.Sum(run => run.Length), int.MaxValue / 2);
                var buffer = GC.AllocateUninitializedArray<byte>(clusters + BufferAlignment, pinned: true);
                var data = Align(buffer)[..clusters];
                ReadRuns(listRuns, 0, data);
                list = data[..length];
            }
            for (var offset = 0; offset + 0x18 <= list.Length;)
            {
                var entry = list[offset..];
                var number = NtfsIndex.RecordNumber(NtfsIndex.U64(entry, 0x10));
                if (NtfsIndex.U32(entry, 0) == 0x80 && entry[6] == 0 && number != 0) extensions.Add(number);
                var length = NtfsIndex.U16(entry, 4);
                if (length < 0x18) throw new IOException("The NTFS attribute list is invalid.");
                offset += length;
            }
        }
        foreach (var number in extensions)
            AddDataRuns(GetRecord(number) ?? throw new IOException("Part of the NTFS file index is missing."), runs);

        runs.Sort((left, right) => left.Start.CompareTo(right.Start));
        long expected = 0;
        foreach (var run in runs)
        {
            if (run.Start != expected) throw new IOException("Part of the NTFS file index is missing.");
            expected += run.Length;
        }
        if (expected < indexLength) throw new IOException("Part of the NTFS file index is missing.");
        return runs;
    }

    private void AddDataRuns(byte[] record, List<Run> runs)
    {
        foreach (var attribute in new NtfsIndex.AttributeReader(record))
            if (attribute.Type == 0x80 && attribute.IsUnnamed && !attribute.IsResident)
                DecodeRuns(attribute.Runs, attribute.StartCluster, clusterSize, runs);
    }

    internal static void DecodeRuns(ReadOnlySpan<byte> data, long startCluster, int clusterSize, List<Run> runs)
    {
        long cluster = 0, position = checked(startCluster * clusterSize);
        while (data[0] != 0)
        {
            int lengthBytes = data[0] & 0xF, offsetBytes = data[0] >> 4;
            if (lengthBytes is 0 or > 8 || offsetBytes is 0 or > 8)
                throw new IOException("The NTFS file index has an unsupported layout.");
            var length = checked(ReadSigned(data.Slice(1, lengthBytes)) * clusterSize);
            cluster += ReadSigned(data.Slice(1 + lengthBytes, offsetBytes));
            if (length <= 0 || cluster < 0) throw new IOException("The NTFS file index has an invalid layout.");
            runs.Add(new(position, length, checked(cluster * clusterSize)));
            position += length;
            data = data[(1 + lengthBytes + offsetBytes)..];
        }
    }

    private static long ReadSigned(ReadOnlySpan<byte> data)
    {
        long value = (sbyte)data[^1];
        for (var index = data.Length - 2; index >= 0; index--) value = (value << 8) | data[index];
        return value;
    }

    private void ReadRuns(List<Run> runs, long start, Span<byte> destination)
    {
        foreach (var run in runs)
        {
            if (destination.IsEmpty) return;
            var skip = start - run.Start;
            if (skip >= run.Length) continue;
            var part = destination[..(int)Math.Min(destination.Length, run.Length - skip)];
            ReadVolume(run.VolumeOffset + skip, part);
            start += part.Length;
            destination = destination[part.Length..];
        }
        if (!destination.IsEmpty) throw new EndOfStreamException("The NTFS file index ended unexpectedly.");
    }

    private void ReadVolume(long offset, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            var position = new NativeOverlapped { OffsetLow = (int)offset, OffsetHigh = (int)(offset >> 32) };
            if (!ReadFile(volume, ref MemoryMarshal.GetReference(destination), destination.Length, out var read, ref position))
                throw LastError("Cannot read the NTFS file index.");
            if (read <= 0) throw new EndOfStreamException("The NTFS file index ended unexpectedly.");
            offset += read;
            destination = destination[read..];
        }
    }

    /// <returns>Null when the record is no longer in use.</returns>
    private byte[]? GetRecord(long number)
    {
        // The reply has a 12-byte header and holds the nearest earlier record if this one is not in use.
        // NTFS returns records with the fixups already applied.
        var output = new byte[12 + recordSize];
        Control(GetNtfsFileRecord, BitConverter.GetBytes(number), output);
        return NtfsIndex.RecordNumber(NtfsIndex.U64(output, 0)) == number ? output[12..] : null;
    }

    private void Control(uint code, byte[] input, byte[] output)
    {
        if (!DeviceIoControl(volume, code, input, input.Length, output, output.Length, out _, IntPtr.Zero))
            throw LastError("The NTFS file index is not available.");
    }

    private static Span<byte> Align(byte[] pinned)
    {
        var address = (long)Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0);
        var skip = (int)((BufferAlignment - address % BufferAlignment) % BufferAlignment);
        return pinned.AsSpan(skip, pinned.Length - BufferAlignment);
    }

    // Resolving through a handle also finds the right volume for mounted folders and substituted drives.
    private static (string VolumePath, ulong Reference) Locate(string path)
    {
        using var folder = Open(@"\\?\" + path, ReadAttributes, BackupSemantics);
        if (!GetFileInformationByHandle(folder, out var info)) throw LastError("Cannot identify the folder.");
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandle(folder, buffer, buffer.Length, VolumeNameGuid);
        if (length == 0 || length >= buffer.Length) throw LastError("Cannot identify the volume.");
        var end = Array.IndexOf(buffer, '}', 0, length);
        if (end < 0) throw new IOException("Cannot identify the volume.");
        return (new string(buffer, 0, end + 1), ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    // A direct attribute query can hide cloud-file links that a folder listing shows.
    private static FileAttributes GetListedAttributes(string path)
    {
        using var search = FindFirstFile(@"\\?\" + path, out var data);
        return search.IsInvalid ? throw LastError("Cannot read the item's attributes.") : data.Attributes;
    }

    private static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var handle = CreateFile(path, access, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = LastError("Cannot open the volume or folder.");
        handle.Dispose();
        throw error;
    }

    private static IOException LastError(string message) => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    private const uint GenericRead = 0x80000000, ReadAttributes = 0x80, BackupSemantics = 0x02000000;
    private const uint VolumeNameGuid = 1, GetNtfsVolumeData = 0x00090064, GetNtfsFileRecord = 0x00090068;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, ref byte buffer, int length, out int read, ref NativeOverlapped position);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputLength,
        [Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, int length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileAccess.HandleInfo info);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern FindHandle FindFirstFile(string path, out FindData data);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr search);

    private sealed class FindHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow, ReparseTag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }
}
