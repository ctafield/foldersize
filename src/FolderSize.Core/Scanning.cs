namespace FolderSize.Core;

public sealed class ScanNode(string name, ScanNode? parent, bool isDirectory)
{
    public string Name { get; } = name;
    public ScanNode? Parent { get; } = parent;
    public bool IsDirectory { get; } = isDirectory;
    public bool IsScanned { get; internal set; }
    public bool HasErrors { get; internal set; }
    public long Size { get; internal set; }
    public DateTime LastWriteUtc { get; internal set; }
    public List<ScanNode> Children { get; } = [];
    public string FullPath => Parent is null ? Name : Path.Combine(Parent.FullPath, Name);

    public IEnumerable<ScanNode> Files()
    {
        var pending = new Stack<ScanNode>();
        pending.Push(this);
        while (pending.TryPop(out var node))
        {
            if (!node.IsDirectory) yield return node;
            else foreach (var child in node.Children) pending.Push(child);
        }
    }
}

public sealed record FileIssue(string Path, string Message);
public sealed record WorkProgress(long Files, long Bytes, string Phase);
public sealed record ScanResult(ScanNode Root, long FileCount, IReadOnlyList<FileIssue> Issues);

public static class FileErrors
{
    public static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

public sealed class FolderScanner
{
    private static readonly TimeSpan FolderReadLimit = TimeSpan.FromMilliseconds(500);

    /// <param name="useFileIndex">
    /// Allows an elevated process to read the NTFS file index when a recursive scan is not quick to finish.
    /// Leave this off when checking folder contents before a destructive operation.
    /// </param>
    public ScanResult Scan(string path, bool recursive, IProgress<WorkProgress>? progress = null,
        CancellationToken cancellationToken = default, bool useFileIndex = false)
    {
        path = Path.GetFullPath(path);
        var rootInfo = new DirectoryInfo(path);
        if (!rootInfo.Exists) throw new DirectoryNotFoundException($"Folder not found: {path}");
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Choose a real folder, not a junction or symbolic link.");

        ScanResult? result = null;
        if (useFileIndex && recursive && OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            // The index covers the whole volume, so reading it would slow down scans of small folders.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(FolderReadLimit);
            try { result = new FolderWalk(path, true, progress, limit.Token).Run(); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = NtfsIndexReader.TryScan(path, progress, cancellationToken);
            }
        }
        result ??= new FolderWalk(path, recursive, progress, cancellationToken).Run();
        progress?.Report(new(result.FileCount, result.Root.Size, "Scan complete"));
        return result;
    }

    /// <param name="folders">Scanned folders, with every parent before its descendants.</param>
    internal static void AddTotals(List<ScanNode> folders, CancellationToken token)
    {
        for (var index = folders.Count - 1; index >= 0; index--)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders[index];
            foreach (var child in folder.Children)
            {
                folder.Size = checked(folder.Size + child.Size);
                folder.HasErrors |= child.HasErrors;
            }
        }
    }
}
public static class SizeText
{
    public static string Format(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:N2} {units[unit]}";
    }
}
