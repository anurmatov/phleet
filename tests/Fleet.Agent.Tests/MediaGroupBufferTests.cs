using System.Collections.Concurrent;
using Fleet.Agent.Models;
using Fleet.Agent.Services;

namespace Fleet.Agent.Tests;

public class MediaGroupBufferTests
{
    /// <summary>
    /// Polls until <paramref name="collection"/> holds <paramref name="expected"/> items or the
    /// timeout elapses. A generous ceiling costs nothing on a healthy run (it returns as soon as
    /// the condition holds) and removes the fixed-sleep flake on a loaded CI runner. Deliberately
    /// returns rather than throwing on timeout — the caller's assertion reports the real count.
    /// </summary>
    private static async Task WaitForCountAsync<T>(
        IReadOnlyCollection<T> collection, int expected, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (collection.Count < expected && DateTime.UtcNow < deadline)
            await Task.Delay(25);
    }

    /// <summary>
    /// Waits for the debounced flush, then a little longer so a wrong second flush is caught too.
    /// The extra wait cannot fail a good run: a late runner only makes it longer.
    /// </summary>
    private static async Task WaitForSingleFlushAsync(IReadOnlyCollection<IncomingMessage> received)
    {
        await WaitForCountAsync(received, 1);
        await Task.Delay(600);
    }

    private static IncomingMessage MakeTemplate(long chatId = 1) => new()
    {
        ChatId = chatId,
        UserId = 100,
        Text = "",
        Sender = "@user",
        IsGroupChat = false,
    };

    private static MessageImage MakeImage(byte seed = 1) =>
        new(new byte[] { seed }, "image/jpeg");

    // ── a flush that throws ──────────────────────────────────────────────────

    [Fact]
    public async Task DebouncedFlushThatThrows_IsLoggedWithTheGroupAndNotTheCaption()
    {
        // The debounced flush runs on a task nobody awaits. When routing the album throws, the
        // album is gone; this is the only record that it ever arrived.
        var logger = new CapturingLogger<MediaGroupBufferTests>();
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000, logger);
        var template = MakeTemplate(chatId: 42) with { Text = "CAPTION-NOT-FOR-LOGS", StrippedText = "CAPTION-NOT-FOR-LOGS" };

        await buffer.AddPhotoAsync("42:album-7", MakeImage(), template,
            _ => throw new InvalidOperationException("routing failed"));

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (logger.Entries.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, entry.Level);
        Assert.Contains("Media group flush failed and the album was dropped", entry.Message);
        Assert.Contains("group=42:album-7", entry.Message);
        Assert.Contains("images=1", entry.Message);
        Assert.DoesNotContain("CAPTION-NOT-FOR-LOGS", entry.Message);
    }

    [Fact]
    public async Task CappedAddWhoseFlushThrows_IsLoggedToo()
    {
        var logger = new CapturingLogger<MediaGroupBufferTests>();
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000, logger);

        Assert.True(await buffer.TryAddPhotoWithCapAsync("42:album-8", MakeImage(), MakeTemplate(chatId: 42), maxImages: 10,
            _ => throw new InvalidOperationException("routing failed")));

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (logger.Entries.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Contains("group=42:album-8", Assert.Single(logger.Entries).Message);
    }

    // ── basic flush ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingAdditions_FlushAllAcceptedImages(bool capped)
    {
        const int workers = 8;
        const int perWorker = 32;
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource<IncomingMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var template = MakeTemplate();
        Task Flush(IncomingMessage message)
        {
            delivered.SetResult(message);
            return Task.CompletedTask;
        }

        var additions = Enumerable.Range(0, workers).Select(async _ =>
        {
            await start.Task;
            for (var i = 0; i < perWorker; i++)
            {
                if (capped)
                    Assert.True(await buffer.TryAddPhotoWithCapAsync("overlap", MakeImage(), template, workers * perWorker, Flush));
                else
                    await buffer.AddPhotoAsync("overlap", MakeImage(), template, Flush);
            }
        }).ToArray();

        start.SetResult();
        await Task.WhenAll(additions);
        var album = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(workers * perWorker, album.Images.Count);
    }

    [Fact]
    public async Task SinglePhoto_FlushesAfterDebounce_WithOneImage()
    {
        // Arrange — very short maxTotalMs so the test stays fast
        var buffer = new MediaGroupBuffer(maxTotalMs: 5000);
        var received = new ConcurrentBag<IncomingMessage>();

        // Act
        await buffer.AddPhotoAsync("g1", MakeImage(), MakeTemplate(), m =>
        {
            received.Add(m);
            return Task.CompletedTask;
        });

        await WaitForSingleFlushAsync(received);

        // Assert
        var message = Assert.Single(received);
        Assert.Single(message.Images);
    }

    [Fact]
    public async Task ThreePhotosWithinDebounce_FlushesOnce_WithAllThreeImages()
    {
        // Photos arrive 200 ms apart — all within the 1500 ms debounce window.
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("g2", MakeImage(1), MakeTemplate(), flush);
        await Task.Delay(200);
        await buffer.AddPhotoAsync("g2", MakeImage(2), MakeTemplate(), flush);
        await Task.Delay(200);
        await buffer.AddPhotoAsync("g2", MakeImage(3), MakeTemplate(), flush);

        await WaitForSingleFlushAsync(received);

        // All three photos in a single flush
        var message = Assert.Single(received);
        Assert.Equal(3, message.Images.Count);
    }

    [Fact]
    public async Task TwoGroups_FlushIndependently()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        // Two groups debounce on independent timers, so the two flush callbacks run
        // concurrently — List<T>.Add would be a data race, and a fixed 1700 ms sleep
        // left only 200 ms of slack over the debounce, which CI scheduler slop
        // exhausted. Collect thread-safely and poll for the expected count instead.
        var received = new ConcurrentBag<IncomingMessage>();

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("groupA", MakeImage(1), MakeTemplate(chatId: 1), flush);
        await buffer.AddPhotoAsync("groupB", MakeImage(2), MakeTemplate(chatId: 2), flush);

        await WaitForCountAsync(received, 2);

        // Two independent flushes
        Assert.Equal(2, received.Count);
        Assert.Equal(1, received.Single(m => m.ChatId == 1).Images.Count);
        Assert.Equal(1, received.Single(m => m.ChatId == 2).Images.Count);
    }

    // ── hard cap (maxTotalMs) ────────────────────────────────────────────────

    [Fact]
    public async Task HardCap_ForceFlushesWhenTotalTimeExceeded()
    {
        // maxTotalMs = 100 ms; photos keep arriving every ~150 ms (resetting debounce).
        // After the cap elapses, the next arrival force-flushes even though the debounce
        // would keep resetting. Delays are 50 % above the cap so CI scheduler slop can't
        // leave the elapsed comparison on the exact boundary (previously flaky with
        // cap=200, delays=100, total=200 — zero margin).
        var buffer = new MediaGroupBuffer(maxTotalMs: 100);
        var received = new List<IncomingMessage>();

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("g3", MakeImage(1), MakeTemplate(), flush);
        await Task.Delay(150);
        // Second arrival is ~150 ms after the first — elapsed already exceeds the
        // 100 ms cap, so this call triggers the force-flush synchronously before
        // returning (FlushGroupAsync is awaited inside AddPhotoAsync on the
        // force-flush path, so no trailing sleep is needed).
        await buffer.AddPhotoAsync("g3", MakeImage(2), MakeTemplate(), flush);

        Assert.Single(received);
    }

    // ── GetImageCount ────────────────────────────────────────────────────────

    [Fact]
    public async Task GetImageCount_ReturnsCorrectCount()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        await buffer.AddPhotoAsync("cnt", MakeImage(1), MakeTemplate(), m =>
        {
            received.Add(m);
            return Task.CompletedTask;
        });
        await buffer.AddPhotoAsync("cnt", MakeImage(2), MakeTemplate(), m =>
        {
            received.Add(m);
            return Task.CompletedTask;
        });

        Assert.Equal(2, buffer.GetImageCount("cnt"));

        await WaitForCountAsync(received, 1);
        // After flush the entry is removed
        Assert.Equal(0, buffer.GetImageCount("cnt"));
    }

    [Fact]
    public void GetImageCount_UnknownGroup_ReturnsZero()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        Assert.Equal(0, buffer.GetImageCount("nonexistent"));
    }

    // ── null images (skipped downloads) ─────────────────────────────────────

    [Fact]
    public async Task NullImage_DoesNotInflateCount_ButResetsDebounce()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("g4", MakeImage(1), MakeTemplate(), flush);
        // Skipped image (download failed)
        await buffer.AddPhotoAsync("g4", null, MakeTemplate(), flush);

        Assert.Equal(1, buffer.GetImageCount("g4"));

        await WaitForSingleFlushAsync(received);

        // Only the 1 non-null image in the result
        var message = Assert.Single(received);
        Assert.Single(message.Images);
    }

    // ── template (metadata from first update) ───────────────────────────────

    [Fact]
    public async Task FlushedMessage_UsesFirstUpdateMetadata()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        var firstTemplate = MakeTemplate(chatId: 42);
        var secondTemplate = MakeTemplate(chatId: 99); // different chatId — must be ignored

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("g5", MakeImage(1), firstTemplate, flush);
        await buffer.AddPhotoAsync("g5", MakeImage(2), secondTemplate, flush);

        await WaitForSingleFlushAsync(received);

        var message = Assert.Single(received);
        Assert.Equal(42L, message.ChatId); // first template wins
    }

    // ── caption concatenation (AC#MEDIUM) ───────────────────────────────────

    [Fact]
    public async Task Captions_FromMultiplePhotos_AreConcatenatedAndDeduped()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        static IncomingMessage Captioned(string caption) => new()
        {
            ChatId = 1, UserId = 1, Text = caption, StrippedText = caption,
            Sender = "@u", IsGroupChat = false,
        };

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("cap1", MakeImage(1), Captioned("photo one"), flush);
        await buffer.AddPhotoAsync("cap1", MakeImage(2), Captioned("photo two"), flush);
        // duplicate of first — should appear only once
        await buffer.AddPhotoAsync("cap1", MakeImage(3), Captioned("photo one"), flush);

        await WaitForSingleFlushAsync(received);

        var message = Assert.Single(received);
        // "photo one" and "photo two" joined; "photo one" deduped
        Assert.Equal("photo one photo two", message.StrippedText);
    }

    [Fact]
    public async Task Captions_EmptyCaption_NotIncluded()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();

        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        await buffer.AddPhotoAsync("cap2", MakeImage(1), MakeTemplate(), flush);
        await buffer.AddPhotoAsync("cap2", MakeImage(2), MakeTemplate(), flush);

        await WaitForSingleFlushAsync(received);

        var message = Assert.Single(received);
        Assert.Equal("", message.StrippedText); // no captions → empty string
    }

    // ── AC#6: count cap (TryAddPhotoWithCapAsync returns false) ─────────────

    [Fact]
    public async Task TryAddPhotoWithCap_RejectsWhenAtCap()
    {
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();
        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        const int cap = 2;
        Assert.True(await buffer.TryAddPhotoWithCapAsync("g6", MakeImage(1), MakeTemplate(), cap, flush));
        Assert.True(await buffer.TryAddPhotoWithCapAsync("g6", MakeImage(2), MakeTemplate(), cap, flush));
        // cap reached — third photo rejected
        Assert.False(await buffer.TryAddPhotoWithCapAsync("g6", MakeImage(3), MakeTemplate(), cap, flush));

        await WaitForSingleFlushAsync(received);

        // Only the two accepted photos in the flush
        var message = Assert.Single(received);
        Assert.Equal(2, message.Images.Count);
    }

    [Fact]
    public async Task TryAddPhotoWithCap_AcceptsNullImageBelowCap()
    {
        // A null image (skipped download) still counts as an "accepted" slot
        // so the debounce timer resets — but it must not inflate the image count.
        var buffer = new MediaGroupBuffer(maxTotalMs: 10_000);
        var received = new ConcurrentBag<IncomingMessage>();
        Func<IncomingMessage, Task> flush = m => { received.Add(m); return Task.CompletedTask; };

        Assert.True(await buffer.TryAddPhotoWithCapAsync("g7", MakeImage(1), MakeTemplate(), 5, flush));
        Assert.True(await buffer.TryAddPhotoWithCapAsync("g7", null,         MakeTemplate(), 5, flush));

        await WaitForSingleFlushAsync(received);

        var message = Assert.Single(received);
        // null photo skipped — only 1 real image
        Assert.Single(message.Images);
    }
}
