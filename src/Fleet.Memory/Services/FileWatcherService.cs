using System.Collections.Concurrent;
using System.Threading.Channels;
using Fleet.Memory.Configuration;
using Fleet.Memory.Data;
using Fleet.Memory.Models;
using Microsoft.Extensions.Options;

namespace Fleet.Memory.Services;

public sealed class FileWatcherService(
    MemoryService memoryService,
    MemoryFileStore fileStore,
    IVectorIndex vectorStore,
    MemorySizeGuidance sizeGuidance,
    IOptions<StorageOptions> storageOptions,
    ILogger<FileWatcherService> logger) : BackgroundService
{
    private readonly string _basePath = storageOptions.Value.Path;
    private readonly TimeSpan _pollingInterval = TimeSpan.FromSeconds(storageOptions.Value.PollingIntervalSeconds);
    private readonly Channel<FileChangeEvent> _channel = Channel.CreateBounded<FileChangeEvent>(1000);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _debounce = new();
    private readonly ConcurrentDictionary<string, DateTime> _knownFiles = new();
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RetryTick = TimeSpan.FromSeconds(1);

    // Files whose index entry could not be written or removed. See PendingIndexWork: they are
    // retried with backoff until the index agrees with the disk, so an outage of the vector store
    // or the embedder no longer leaves a memory unsearchable until the next restart.
    private readonly PendingIndexWork _pendingIndex = new(
        memoryService.IndexFileAsync, memoryService.RemoveFromIndexAsync, TimeProvider.System, logger);

    // The files as StartAsync read them, for the scan that follows to use once.
    private (List<MemoryDocument> Documents, int Corrupt)? _readAtStart;

    /// <summary>
    /// Reads the memory files and enters them in the catalogue before anything else starts. The
    /// host starts its services one after the other and the web server last, so the service does
    /// not listen until it knows which memories exist. Were the catalogue filled by the scan in
    /// <see cref="ExecuteAsync"/> instead, a search arriving in the first seconds would find it
    /// empty and answer a query for a memory's id with that id's nearest neighbours.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        fileStore.EnsureDirectories();
        var read = await fileStore.ListAllAsync();
        memoryService.SeedCatalogue(read.Documents);
        _readAtStart = read;
        logger.LogInformation("Read {Count} memory file(s): searchable by id, title and tag from now on", read.Documents.Count);

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ensure directories and Qdrant collection exist
        fileStore.EnsureDirectories();
        await vectorStore.EnsureCollectionAsync(stoppingToken);

        // Clean up stale temp files from any prior crashed write operations
        fileStore.CleanStaleTempFiles();

        // Full index on startup
        await FullIndexAsync(stoppingToken);

        // Start watching for changes
        using var watcher = new FileSystemWatcher(_basePath)
        {
            IncludeSubdirectories = true,
            Filter = "*.md",
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
        };

        watcher.Created += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Created);
        watcher.Changed += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Modified);
        watcher.Deleted += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Deleted);
        watcher.Renamed += (_, e) =>
        {
            EnqueueChange(e.OldFullPath, FileChangeType.Deleted);
            EnqueueChange(e.FullPath, FileChangeType.Created);
        };

        watcher.EnableRaisingEvents = true;
        logger.LogInformation("File watcher started on {Path}", _basePath);

        // Start polling loop for Docker volume mount changes
        _ = Task.Run(() => PollForChangesAsync(stoppingToken), stoppingToken);

        // Retry what could not be indexed. Its own loop: the polling interval is tens of seconds and
        // says nothing about when the index is back.
        _ = Task.Run(() => RetryPendingIndexAsync(stoppingToken), stoppingToken);

        // Process change events
        await foreach (var change in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessChangeAsync(change, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing file change: {Path} ({Type})", change.FilePath, change.ChangeType);
            }
        }
    }

    /// <summary>
    /// Brings the index in line with every file on disk, once, at start. The files were read and
    /// entered in the catalogue by <see cref="StartAsync"/>, so a search by id, title or tag works
    /// before the first memory is embedded. Here the index's payloads are read once: a file the
    /// index already holds exactly is not embedded again, and what remains (new and changed files,
    /// and every file after a change of the index format, the embedding model or the section
    /// settings) is embedded one after the other.
    /// </summary>
    internal async Task FullIndexAsync(CancellationToken ct)
    {
        logger.LogInformation("Starting full index of {Path}", _basePath);

        // What StartAsync read a moment ago; read here when the scan is run by itself.
        var (allDocs, corrupt) = _readAtStart ?? await fileStore.ListAllAsync();
        _readAtStart = null;
        memoryService.SeedCatalogue(allDocs);
        var existingKeys = await memoryService.LoadIndexStateAsync(ct);
        var before = memoryService.IndexCounts;

        var filePathsOnDisk = new HashSet<string>();

        var indexed = 0;
        var indexFailures = 0;
        foreach (var doc in allDocs)
        {
            filePathsOnDisk.Add(doc.FilePath);

            // Through the same door as the watcher's events and the retries: one caller per path,
            // and a file that changes while the scan is embedding it (a write through the API, say)
            // is done again instead of being left with its older content indexed.
            switch (await _pendingIndex.ApplyAsync(doc.FilePath, ct))
            {
                case PendingIndexWork.Outcome.Indexed:
                case PendingIndexWork.Outcome.Stale:
                    indexed++;
                    break;
                case PendingIndexWork.Outcome.Corrupt:
                    corrupt++;
                    // Not recorded as seen, as before: the polling loop reports it once more.
                    continue;
                case PendingIndexWork.Outcome.Deferred:
                    indexFailures++;
                    break;
            }

            // Known to the polling loop as it is now. A file that is still waiting is asked about
            // again by the retries, not by the polling loop.
            var fileInfo = new FileInfo(doc.FilePath);
            if (fileInfo.Exists)
                _knownFiles[doc.FilePath] = fileInfo.LastWriteTimeUtc;
        }

        // Remove orphaned Qdrant points (files that no longer exist)
        var orphans = existingKeys.Except(filePathsOnDisk).ToList();
        foreach (var orphan in orphans)
        {
            try
            {
                await memoryService.RemoveFromIndexAsync(orphan, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove orphan {Path}; it will be retried", orphan);
                _pendingIndex.Defer(orphan);
            }
        }

        var after = memoryService.IndexCounts;
        logger.LogInformation(
            "Full index complete: {Indexed} indexed ({Embedded} embedded in {Sections} sections, {Unchanged} unchanged and not embedded), {Orphans} orphans removed",
            indexed, after.Embedded - before.Embedded, after.Sections - before.Sections, after.Unchanged - before.Unchanged, orphans.Count);

        // #346: the size check reuses the documents parsed above — no extra I/O, no embedding calls.
        // Over-guidance memories were indexed like any other; this only reports them.
        foreach (var (level, message) in sizeGuidance.SummarizeFullScan(indexed, indexFailures, corrupt, allDocs).Lines)
            logger.Log(level, "{SizeCheck}", message);
    }

    private async Task PollForChangesAsync(CancellationToken ct)
    {
        logger.LogInformation("Polling loop started (interval: {Seconds}s)", _pollingInterval.TotalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_pollingInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                var currentFiles = new HashSet<string>();
                var created = 0;
                var modified = 0;
                var deleted = 0;

                // Scan all .md files on disk
                foreach (var filePath in Directory.EnumerateFiles(_basePath, "*.md", SearchOption.AllDirectories))
                {
                    if (IsOutsideTheMemories(filePath))
                        continue;

                    // Skip temp files (belt-and-suspenders; *.md glob already excludes *.md.tmp.*)
                    if (Path.GetFileName(filePath).Contains(".tmp."))
                        continue;

                    currentFiles.Add(filePath);
                    var lastWrite = File.GetLastWriteTimeUtc(filePath);

                    if (_knownFiles.TryGetValue(filePath, out var tracked))
                    {
                        // The file is recorded as seen only once its event is queued. With the
                        // queue full the next pass finds it again, instead of never.
                        if (lastWrite != tracked && _channel.Writer.TryWrite(new FileChangeEvent(filePath, FileChangeType.Modified)))
                        {
                            // Modified
                            _knownFiles[filePath] = lastWrite;
                            modified++;
                        }
                    }
                    else if (_channel.Writer.TryWrite(new FileChangeEvent(filePath, FileChangeType.Created)))
                    {
                        // New file
                        _knownFiles[filePath] = lastWrite;
                        created++;
                    }
                }

                // Detect deleted files
                foreach (var tracked in _knownFiles.Keys)
                {
                    if (!currentFiles.Contains(tracked) && _channel.Writer.TryWrite(new FileChangeEvent(tracked, FileChangeType.Deleted)))
                    {
                        _knownFiles.TryRemove(tracked, out _);
                        deleted++;
                    }
                }

                if (created > 0 || modified > 0 || deleted > 0)
                    logger.LogInformation("Poll detected changes: {Created} new, {Modified} modified, {Deleted} deleted", created, modified, deleted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Error during polling scan");
            }
        }
    }

    /// <summary>Below the storage path, but not a memory: the archive, and the SQLite index's own directory.</summary>
    private bool IsOutsideTheMemories(string filePath) =>
        filePath.Contains("/_archived/") || filePath.Contains("\\_archived\\")
        || filePath.StartsWith(Path.Combine(_basePath, SqliteVectorIndex.DirectoryName) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private void EnqueueChange(string filePath, FileChangeType changeType)
    {
        if (IsOutsideTheMemories(filePath))
            return;

        // Skip temp files from atomic write operations (belt-and-suspenders; they don't
        // end in .md so the FileSystemWatcher filter already excludes them)
        if (Path.GetFileName(filePath).Contains(".tmp."))
            return;

        // Debounce: only queue if enough time has passed since last event for this path
        var now = DateTimeOffset.UtcNow;
        if (_debounce.TryGetValue(filePath, out var lastEvent) && now - lastEvent < DebounceInterval)
        {
            _debounce[filePath] = now;
            return;
        }

        _debounce[filePath] = now;
        _channel.Writer.TryWrite(new FileChangeEvent(filePath, changeType));
    }

    private async Task RetryPendingIndexAsync(CancellationToken ct)
    {
        using var tick = new PeriodicTimer(RetryTick);
        try
        {
            while (await tick.WaitForNextTickAsync(ct))
            {
                try
                {
                    await _pendingIndex.RetryDueAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Index retry pass failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ProcessChangeAsync(FileChangeEvent change, CancellationToken ct)
    {
        // Additional debounce: wait a bit then check the latest timestamp
        await Task.Delay(DebounceInterval, ct);

        logger.LogInformation("File {Type}: {Path}", change.ChangeType, change.FilePath);

        // The disk decides what the index should hold, not the event: a file that exists is indexed
        // and one that is gone is removed. A failure of the index or the embedder is not thrown here;
        // the path waits in _pendingIndex and is retried until it goes through.
        await _pendingIndex.ApplyAsync(change.FilePath, ct);

        // Whatever the outcome, the polling loop must not report this state of the file again: a
        // deferred path is retried by _pendingIndex, and a corrupt file is not helped by asking again.
        var fileInfo = new FileInfo(change.FilePath);
        if (fileInfo.Exists)
            _knownFiles[change.FilePath] = fileInfo.LastWriteTimeUtc;
        else
            _knownFiles.TryRemove(change.FilePath, out _);
    }

    private record FileChangeEvent(string FilePath, FileChangeType ChangeType);

    private enum FileChangeType
    {
        Created,
        Modified,
        Deleted
    }
}
