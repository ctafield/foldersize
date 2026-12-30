using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace FolderSize.Core;

/// <summary>Reads folders in parallel, one folder per worker at a time.</summary>
internal sealed class FolderWalk(string path, bool recursive, IProgress<WorkProgress>? progress, CancellationToken token)
{
    private const int ProgressBatch = 256;

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false,
        AttributesToSkip = 0, ReturnSpecialDirectories = false, BufferSize = 65536
    };

    private readonly object queueGate = new();
    private readonly Stack<ScanNode> pending = new();
    private int active;
    private ExceptionDispatchInfo? failure;

    private readonly object progressGate = new();
    private readonly Stopwatch timer = Stopwatch.StartNew();
    private bool reported;
    private long count, bytes;

    private readonly ConcurrentDictionary<ScanNode, List<FileIssue>> folderIssues = new();

    public ScanResult Run()
    {
        var root = new ScanNode(path, null, true);
        pending.Push(root);
        var workers = recursive ? Math.Min(Environment.ProcessorCount, 8) : 1;
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, _ => Work());
        failure?.Throw();

        // Collect in a fixed order so worker timing never changes the results.
        var folders = new List<ScanNode>();
        var issues = new List<FileIssue>();
        var remaining = new Stack<ScanNode>();
        remaining.Push(root);
        while (remaining.TryPop(out var folder))
        {
            folders.Add(folder);
            if (folderIssues.TryGetValue(folder, out var found)) issues.AddRange(found);
            foreach (var child in folder.Children)
                if (child.IsDirectory && child.IsScanned) remaining.Push(child);
        }
        FolderScanner.AddTotals(folders, token);
        return new(root, count, issues);
    }

    private void Work()
    {
        try
        {
            while (TryTake(out var folder))
            {
                var subfolders = Read(folder);
                lock (queueGate)
                {
                    foreach (var subfolder in subfolders) pending.Push(subfolder);
                    active--;
                    Monitor.PulseAll(queueGate);
                }
            }
        }
        catch (Exception ex)
        {
            lock (queueGate)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
                Monitor.PulseAll(queueGate);
            }
        }
    }

    private bool TryTake(out ScanNode folder)
    {
        lock (queueGate)
        {
            while (failure is null)
            {
                if (pending.TryPop(out folder!))
                {
                    active++;
                    return true;
                }
                if (active == 0) break;
                Monitor.Wait(queueGate);
            }
        }
        folder = null!;
        return false;
    }

    private List<ScanNode> Read(ScanNode node)
    {
        token.ThrowIfCancellationRequested();
        var subfolders = new List<ScanNode>();
        var issues = new List<FileIssue>();
        var entriesSeen = 0;
        long files = 0, size = 0;
        node.IsScanned = true;
        try
        {
            var entries = new FileSystemEnumerable<ScanNode?>(node.FullPath, (ref FileSystemEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        issues.Add(new(entry.ToFullPath(), "Skipped junction or symbolic link."));
                        return null;
                    }
                    return new ScanNode(entry.FileName.ToString(), node, entry.IsDirectory)
                    {
                        LastWriteUtc = entry.LastWriteTimeUtc.UtcDateTime,
                        Size = entry.IsDirectory ? 0 : entry.Length,
                        IsScanned = !entry.IsDirectory
                    };
                }
                catch (Exception ex) when (FileErrors.IsExpected(ex))
                {
                    issues.Add(new(entry.ToFullPath(), ex.Message));
                    return null;
                }
            }, Options);
            foreach (var child in entries)
            {
                if (child is null) continue;
                node.Children.Add(child);
                if (!child.IsDirectory)
                {
                    files++;
                    size += child.Size;
                }
                else if (recursive) subfolders.Add(child);
                if (++entriesSeen < ProgressBatch) continue;
                AddProgress(files, size);
                entriesSeen = 0;
                files = size = 0;
            }
        }
        catch (Exception ex) when (FileErrors.IsExpected(ex))
        {
            issues.Add(new(node.FullPath, ex.Message));
        }
        if (entriesSeen > 0) AddProgress(files, size);
        if (issues.Count > 0)
        {
            node.HasErrors = true;
            folderIssues[node] = issues;
        }
        return subfolders;
    }

    private void AddProgress(long files, long size)
    {
        lock (progressGate)
        {
            count += files;
            bytes += size;
            if (progress is null || (reported && timer.ElapsedMilliseconds < 100)) return;
            reported = true;
            progress.Report(new(count, bytes, "Scanning"));
            timer.Restart();
        }
    }
}
