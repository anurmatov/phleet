using System.Collections.Concurrent;
using Fleet.Agent.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Agent.Services;

/// <summary>
/// Buffers photos that arrive as part of a Telegram media group (multiple photos sent together).
/// Each photo in a group arrives as a separate Update with the same MediaGroupId.
///
/// Flushing rules:
/// - Debounce: flush 1500 ms after the last received photo (timer resets on each arrival).
/// - Hard cap: if photos keep trickling in for longer than <paramref name="maxTotalMs"/>, force-flush.
/// - Size cap: images beyond <paramref name="maxImages"/> are dropped before calling AddPhotoAsync;
///   the caller is responsible for issuing the user-facing warning before dropping.
/// </summary>
internal sealed class MediaGroupBuffer
{
    private const int DebounceWindowMs = 1500;

    private readonly int _maxTotalMs;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, MediaGroupState> _groups = new();

    public MediaGroupBuffer(int maxTotalMs, ILogger? logger = null)
    {
        _maxTotalMs = maxTotalMs;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Returns the number of non-null images already buffered for a group, or 0 if the group is unknown.</summary>
    public int GetImageCount(string groupKey)
    {
        if (_groups.TryGetValue(groupKey, out var state))
        {
            lock (state) return state.Images.Count;
        }
        return 0;
    }

    /// <summary>
    /// Atomically checks the image count and adds the photo under the same lock.
    /// Returns <c>true</c> if the photo was accepted;
    /// returns <c>false</c> if the group is already at or above <paramref name="maxImages"/>.
    /// </summary>
    public async Task<bool> TryAddPhotoWithCapAsync(
        string groupKey,
        MessageImage? image,
        IncomingMessage template,
        int maxImages,
        Func<IncomingMessage, Task> flush)
    {
        var now = DateTimeOffset.UtcNow;
        bool forceFlushNow;
        CancellationTokenSource? oldCts;
        CancellationToken debounce = default;

        while (true)
        {
            var state = _groups.GetOrAdd(groupKey, _ => new MediaGroupState(template, now));
            lock (state)
            {
                if (state.Flushed)
                    continue;

                // Atomic: check AND add under the same lock — no race window.
                if (state.Images.Count >= maxImages)
                    return false;

                if (image is not null)
                    state.Images.Add(image);
                var caption = template.StrippedText;
                if (!string.IsNullOrEmpty(caption) && !state.Captions.Contains(caption))
                    state.Captions.Add(caption);

                forceFlushNow = (now - state.FirstReceivedAt).TotalMilliseconds >= _maxTotalMs;
                oldCts = state.DebounceCts;
                if (forceFlushNow)
                    state.DebounceCts = null;
                else
                {
                    var newCts = new CancellationTokenSource();
                    // Another addition can dispose the source as soon as we release the lock.
                    debounce = newCts.Token;
                    state.DebounceCts = newCts;
                }
            }
            break;
        }

        CancelAndDispose(oldCts);

        if (forceFlushNow)
        {
            await FlushGroupAsync(groupKey, flush);
            return true;
        }

        _ = FlushAfterDebounceAsync(groupKey, debounce, flush);

        return true;
    }

    /// <summary>
    /// Register a new photo for a media group identified by <paramref name="groupKey"/>.
    /// <paramref name="image"/> may be null if the photo was skipped (oversized or download failure).
    /// <paramref name="template"/> carries the message metadata from the first photo; subsequent
    /// arrivals for the same group reuse the first photo's metadata.
    /// <paramref name="flush"/> is called exactly once when the group is complete.
    /// </summary>
    public Task AddPhotoAsync(
        string groupKey,
        MessageImage? image,
        IncomingMessage template,
        Func<IncomingMessage, Task> flush)
    {
        var now = DateTimeOffset.UtcNow;
        bool forceFlushNow;
        CancellationTokenSource? oldCts;
        CancellationToken debounce = default;

        while (true)
        {
            var state = _groups.GetOrAdd(groupKey, _ => new MediaGroupState(template, now));
            lock (state)
            {
                if (state.Flushed)
                    continue;

                if (image is not null)
                    state.Images.Add(image);
                // Collect captions from all photos, deduped, for later concatenation on flush.
                var caption = template.StrippedText;
                if (!string.IsNullOrEmpty(caption) && !state.Captions.Contains(caption))
                    state.Captions.Add(caption);

                forceFlushNow = (now - state.FirstReceivedAt).TotalMilliseconds >= _maxTotalMs;
                oldCts = state.DebounceCts;
                if (forceFlushNow)
                    state.DebounceCts = null;
                else
                {
                    var newCts = new CancellationTokenSource();
                    // Another addition can dispose the source as soon as we release the lock.
                    debounce = newCts.Token;
                    state.DebounceCts = newCts;
                }
            }
            break;
        }

        CancelAndDispose(oldCts);

        if (forceFlushNow)
            return FlushGroupAsync(groupKey, flush);

        _ = FlushAfterDebounceAsync(groupKey, debounce, flush);

        return Task.CompletedTask;
    }

    /// <summary>
    /// The debounced flush, which nobody awaits. A flush that throws takes the whole album with
    /// it, so the failure is logged here; unobserved, it left no trace at all. The group key and
    /// the image count identify the album; captions are never logged.
    /// </summary>
    private Task FlushAfterDebounceAsync(string groupKey, CancellationToken debounce, Func<IncomingMessage, Task> flush) =>
        Task.Run(async () =>
        {
            try { await Task.Delay(DebounceWindowMs, debounce); }
            catch (OperationCanceledException) { return; }

            var images = GetImageCount(groupKey);
            try
            {
                await FlushGroupAsync(groupKey, flush);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Media group flush failed and the album was dropped (group={GroupKey}, images={ImageCount})",
                    groupKey, images);
            }
        });

    private async Task FlushGroupAsync(string groupKey, Func<IncomingMessage, Task> flush)
    {
        if (!_groups.TryRemove(groupKey, out var state))
            return;

        IReadOnlyList<MessageImage> images;
        IncomingMessage template;
        string combinedCaption;
        CancellationTokenSource? cts;
        lock (state)
        {
            state.Flushed = true;
            cts = state.DebounceCts;
            state.DebounceCts = null;
            images = [.. state.Images];
            template = state.TemplateMessage;
            combinedCaption = string.Join(" ", state.Captions);
        }

        CancelAndDispose(cts);

        var msg = template with { Images = images, Text = combinedCaption, StrippedText = combinedCaption };
        await flush(msg);
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private sealed class MediaGroupState
    {
        public IncomingMessage TemplateMessage { get; }
        public List<MessageImage> Images { get; } = [];
        public bool Flushed { get; set; }
        /// <summary>Captions from all photos in the group, deduplicated, for concatenation on flush.</summary>
        public List<string> Captions { get; } = [];
        public CancellationTokenSource? DebounceCts { get; set; }
        public DateTimeOffset FirstReceivedAt { get; }

        public MediaGroupState(IncomingMessage template, DateTimeOffset firstReceivedAt)
        {
            TemplateMessage = template;
            FirstReceivedAt = firstReceivedAt;
        }
    }
}
