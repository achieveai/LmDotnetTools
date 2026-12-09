using System.Net;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Row = CodeReviewDaemon.Sample.Agents.ConversationListingCache.Row;

namespace CodeReviewDaemon.Sample.Tests.Agents;

/// <summary>
/// The shared conversation listing that keeps a burst of review launches from each paging the host's whole list
/// (2026-10-22: 13k conversations, list calls went from 2s to 120s timeouts).
/// </summary>
public class ConversationListingCacheTests
{
    private const string Listing = """
        [
          {"threadId":"t1","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"p","lastUpdated":100,"clientToolsDisabled":true},
          {"threadId":"t2","title":"Nova-18-bbbbbbbb","workspace":"ws","mode":"m","provider":"p","lastUpdated":200}
        ]
        """;

    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    private static Func<string, string?, bool> Prefix(string prefix) =>
        (title, _) => title.StartsWith(prefix, StringComparison.Ordinal);

    [Fact]
    public async Task Lookups_by_every_client_in_the_process_share_one_listing_fetch()
    {
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/api/conversations?", Listing)
            .OnJson(HttpMethod.Post, "/provider", "{}");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var cache = NewCache();
        var launch = new LmStreamingS2SClient(http, null, null, null, cache);
        var another = new LmStreamingS2SClient(http, null, null, null, cache);

        (await launch.GetClientToolsDisabledAsync("t1", CancellationToken.None)).Should().BeTrue();
        (await launch.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("t1", "p", true));
        await launch.SwitchProviderAsync("t1", "p2", CancellationToken.None);
        // The provider switch above shows in the copy the other client reads.
        (await another.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("t1", "p2", true));
        (await another.FindConversationAsync(Prefix("Nova-99-"), "ws", "m", CancellationToken.None)).Should().BeNull();

        handler.CountRequests("/api/conversations?").Should().Be(1);
        handler.Requests[0].Uri.Query.Should().Be("?limit=1000&offset=0&sort=created");
    }

    [Fact]
    public async Task The_clients_own_writes_show_in_the_copy_without_a_refetch()
    {
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/api/conversations?", Listing)
            .On(
                r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/conversations",
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"threadId":"fresh"}"""),
                }
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(r => r.Method == HttpMethod.Delete, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        _ = await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None);

        var fresh = await client.ProvisionAsync(
            "ws",
            "p",
            "m",
            null,
            null,
            null,
            null,
            disableClientTools: true,
            CancellationToken.None
        );
        await client.UpdateMetadataAsync(fresh, "Nova-17-cccccccc", null, CancellationToken.None);
        _ = await client.DeleteConversationAsync("t2", CancellationToken.None);

        (await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("fresh", "p", true));
        (await client.FindConversationAsync(Prefix("Nova-18-"), "ws", "m", CancellationToken.None)).Should().BeNull();

        // A preview write shows in the copy too, and a later title-only write keeps it.
        await client.UpdateMetadataAsync(fresh, "Nova-17", "head cccccccc", CancellationToken.None);
        await client.UpdateMetadataAsync(fresh, "Nova-17", null, CancellationToken.None);
        (
            await client.FindConversationAsync(
                (title, preview) => title == "Nova-17" && preview == "head cccccccc",
                "ws",
                "m",
                CancellationToken.None
            )
        )
            .Should()
            .Be(new S2SConversationMatch("fresh", "p", true));
        handler.CountRequests("/api/conversations?").Should().Be(1);
    }

    [Fact]
    public async Task Binding_checks_read_the_hosts_current_binding_not_the_copy()
    {
        // Another caller (the browser, another process) switches t1 after this process fetched its copy.
        var provider = "p";
        var mode = "m";
        var handler = new FakeHttpMessageHandler()
            .On(
                r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""[{"threadId":"t1","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"{{mode}}","provider":"{{provider}}","lastUpdated":100,"clientToolsDisabled":true}]"""
                    ),
                }
            )
            .OnJson(HttpMethod.Post, "/provider", "{}");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        _ = await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None);

        provider = "p-other";
        var resume = () => client.EnsureConversationBindingAsync("t1", "ws", "p", "m", CancellationToken.None);
        _ = await resume.Should().ThrowAsync<ReviewHostContractException>().WithMessage("*differs*");
        // The check left the current row in the copy.
        (await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("t1", "p-other", true));

        await client.EnsureConversationReusableAsync("t1", "ws", "p", "m", CancellationToken.None);
        handler.Requests.Should().ContainSingle(r => r.Method == HttpMethod.Post).Which.Body.Should().Contain("\"p\"");

        mode = "m-other";
        var reuse = () => client.EnsureConversationReusableAsync("t1", "ws", "p", "m", CancellationToken.None);
        _ = await reuse.Should().ThrowAsync<ReviewHostContractException>().WithMessage("*workspace/mode differs*");
    }

    [Fact]
    public async Task A_thread_the_copy_lacks_is_asked_of_the_host_before_it_reads_as_missing()
    {
        // Another process bound t9 after this process fetched its copy, which still trusts its miss.
        var listing = Listing;
        var handler = new FakeHttpMessageHandler().On(
            r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        _ = await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None);

        listing = NewerListing;
        // Within the miss age, but after the copy was fetched.
        _now += TimeSpan.FromSeconds(1);
        (await client.GetClientToolsDisabledAsync("t9", CancellationToken.None)).Should().BeTrue();
        handler.CountRequests("/api/conversations?").Should().Be(2);
    }

    [Fact]
    public async Task Lookups_that_miss_together_share_one_refresh_that_finds_a_thread_newer_than_the_copy()
    {
        // The copy lacks t8 and t9. Another process has since bound t9; t8 is gone.
        var listing = Listing;
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler().OnAsync(
            r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
            async request =>
            {
                var page = listing;
                if (page == NewerListing)
                {
                    _ = refreshing.TrySetResult();
                    await release.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page) };
            }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        _ = await client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None);
        var copies = handler.CountRequests("/api/conversations?");

        listing = NewerListing;
        _now += TimeSpan.FromSeconds(1);
        var t9 = client.GetClientToolsDisabledAsync("t9", CancellationToken.None);
        await refreshing.Task;
        // Starts at the instant t9's refresh did, while that refresh is still paging.
        var t8 = client.GetClientToolsDisabledAsync("t8", CancellationToken.None);
        t8.IsCompleted.Should().BeFalse("the miss waits for the refresh rather than trust the copy");
        release.SetResult();

        (await t9).Should().BeTrue();
        (await t8).Should().BeNull();
        (handler.CountRequests("/api/conversations?") - copies).Should().Be(1, "both misses share one refresh");
    }

    [Fact]
    public async Task Misses_queued_behind_a_slow_scan_share_the_next_scan_however_many_wait()
    {
        // A cold copy, and scans slower than the 30 s miss age. Reviews whose threads are gone arrive while the first
        // scan pages; it started before them, so it cannot prove their misses. The next scan does, once for all.
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var handler = new FakeHttpMessageHandler().OnAsync(
            r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
            async request =>
            {
                // Each scan takes 31 s.
                _now += TimeSpan.FromSeconds(31);
                if (Interlocked.Increment(ref scans) == 1)
                {
                    _ = scanning.TrySetResult();
                    await release.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Listing) };
            }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());

        var first = client.GetClientToolsDisabledAsync("gone-0", CancellationToken.None);
        await scanning.Task;
        var queued = Enumerable
            .Range(1, 4)
            .Select(i => client.GetClientToolsDisabledAsync($"gone-{i}", CancellationToken.None))
            .ToList();
        queued.Should().OnlyContain(lookup => !lookup.IsCompleted, "each miss waits for the scan running");
        release.SetResult();

        (await first).Should().BeNull();
        (await Task.WhenAll(queued)).Should().OnlyContain(disabled => disabled == null);
        handler.CountRequests("/api/conversations?").Should().Be(2, "the queued misses share one scan");
    }

    [Fact]
    public async Task A_scan_that_started_before_a_bound_thread_appeared_does_not_prove_it_absent()
    {
        // A scan of the old listing is still paging when another process binds t9, and this process then looks t9 up.
        var listing = Listing;
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var handler = new FakeHttpMessageHandler().OnAsync(
            r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
            async request =>
            {
                var page = listing;
                if (Interlocked.Increment(ref scans) == 1)
                {
                    _ = scanning.TrySetResult();
                    await release.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page) };
            }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());

        var oldScan = client.FindConversationAsync(Prefix("Nova-17-"), "ws", "m", CancellationToken.None);
        await scanning.Task;
        _now += TimeSpan.FromSeconds(1);
        listing = NewerListing;
        var t9 = client.GetClientToolsDisabledAsync("t9", CancellationToken.None);
        t9.IsCompleted.Should().BeFalse();
        release.SetResult();

        (await oldScan).Should().Be(new S2SConversationMatch("t1", "p", true));
        (await t9).Should().BeTrue("the lookup takes a scan that started after it, not the old one");
        handler.CountRequests("/api/conversations?").Should().Be(2);
    }

    private const string NewerListing =
        """[{"threadId":"t9","title":"Nova-19","workspace":"ws","mode":"m","provider":"p","lastUpdated":300,"clientToolsDisabled":true}]""";

    [Fact]
    public async Task A_copy_at_its_max_age_does_not_answer_a_headless_lookup_even_for_a_thread_it_lists()
    {
        // The copy lists t1 as headless, and the host deletes t1 after. Once the copy reaches its max age, a lookup of
        // t1 scans again and reads t1 as missing, rather than take the stale row as proof that t1 is still there.
        var listing = Listing;
        var handler = new FakeHttpMessageHandler().On(
            r => r.Method == HttpMethod.Get && r.RequestUri!.Query.Contains("offset=", StringComparison.Ordinal),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        (await client.GetClientToolsDisabledAsync("t1", CancellationToken.None)).Should().BeTrue();

        listing = NewerListing;
        _now += TimeSpan.FromMinutes(10);
        (await client.GetClientToolsDisabledAsync("t1", CancellationToken.None)).Should().BeNull();
        handler.CountRequests("/api/conversations?").Should().Be(2, "the expired copy is scanned again");
    }

    [Fact]
    public async Task A_thread_listed_on_two_pages_is_one_row_that_a_write_updates_and_a_delete_removes()
    {
        // A conversation created between the two page reads pushed t onto the second page as well.
        var first = string.Join(
            ",",
            Enumerable.Range(0, 999).Select(i => $$"""{"threadId":"n{{i}}"}""").Append(TwoPageRow)
        );
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "offset=0&", $"[{first}]")
            .OnJson(HttpMethod.Get, "offset=1000&", $"[{TwoPageRow}]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(r => r.Method == HttpMethod.Delete, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, NewCache());
        (await client.FindConversationAsync(Prefix("Nova-5-old"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("t", "p", false));

        await client.UpdateMetadataAsync("t", "Nova-5-new", null, CancellationToken.None);
        (await client.FindConversationAsync(Prefix("Nova-5-old"), "ws", "m", CancellationToken.None)).Should().BeNull();
        (await client.FindConversationAsync(Prefix("Nova-5-new"), "ws", "m", CancellationToken.None))
            .Should()
            .Be(new S2SConversationMatch("t", "p", false));

        _ = await client.DeleteConversationAsync("t", CancellationToken.None);
        (await client.FindConversationAsync(Prefix("Nova-5-"), "ws", "m", CancellationToken.None)).Should().BeNull();
        handler.CountRequests("/api/conversations?").Should().Be(2);
    }

    [Fact]
    public async Task A_copy_is_fetched_again_after_its_max_age_and_for_a_missing_thread_after_the_miss_age()
    {
        var cache = NewCache();
        var fetches = 0;
        Task<IReadOnlyList<Row>> Fetch(CancellationToken ct)
        {
            fetches++;
            return Task.FromResult<IReadOnlyList<Row>>([Listed("t1")]);
        }

        _ = await cache.RowsAsync(Fetch, "t1", CancellationToken.None);
        _now += TimeSpan.FromSeconds(29);
        _ = await cache.RowsAsync(Fetch, "missing", CancellationToken.None);
        fetches.Should().Be(1, "a young copy is trusted to lack the thread");

        _now += TimeSpan.FromSeconds(1);
        _ = await cache.RowsAsync(Fetch, "t1", CancellationToken.None);
        _ = await cache.RowsAsync(Fetch, null, CancellationToken.None);
        fetches.Should().Be(1, "a copy that has the thread, or a whole-listing read, is trusted until the max age");
        _ = await cache.RowsAsync(Fetch, "missing", CancellationToken.None);
        fetches.Should().Be(2);

        _now += TimeSpan.FromMinutes(10);
        _ = await cache.RowsAsync(Fetch, "t1", CancellationToken.None);
        fetches.Should().Be(3);
    }

    [Fact]
    public async Task Concurrent_lookups_wait_for_one_fetch_and_writes_made_during_it_survive()
    {
        var cache = NewCache();
        var pages = new TaskCompletionSource<IReadOnlyList<Row>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = 0;
        Task<IReadOnlyList<Row>> Fetch(CancellationToken ct)
        {
            _ = Interlocked.Increment(ref fetches);
            return pages.Task;
        }

        var first = cache.RowsAsync(Fetch, "t1", CancellationToken.None);
        var second = cache.RowsAsync(Fetch, null, CancellationToken.None);
        // The pages in flight predate both writes.
        cache.Apply("fresh", _ => Listed("fresh"));
        cache.Apply("t1", _ => null);
        pages.SetResult([Listed("t1"), Listed("t2")]);

        (await first).Select(row => row.ThreadId).Should().Equal("fresh", "t2");
        (await second).Select(row => row.ThreadId).Should().Equal("fresh", "t2");
        fetches.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_fetch_leaves_nothing_cached()
    {
        var cache = NewCache();

        var failing = () =>
            cache.RowsAsync(_ => throw new HttpRequestException("timed out"), null, CancellationToken.None);

        _ = await failing.Should().ThrowAsync<HttpRequestException>();
        (await cache.RowsAsync(_ => Task.FromResult<IReadOnlyList<Row>>([Listed("t1")]), null, CancellationToken.None))
            .Should()
            .ContainSingle();
    }

    [Fact]
    public async Task Without_a_copy_a_thread_lookup_pages_by_1000_and_stops_at_the_page_holding_it()
    {
        var full = "[" + string.Join(",", Enumerable.Range(0, 1000).Select(i => $$"""{"threadId":"n{{i}}"}""")) + "]";
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "offset=0&", full)
            .OnJson(HttpMethod.Get, "offset=1000&", """[{"threadId":"old","clientToolsDisabled":true}]""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        (await client.GetClientToolsDisabledAsync("n5", CancellationToken.None)).Should().BeFalse();
        (await client.GetClientToolsDisabledAsync("old", CancellationToken.None)).Should().BeTrue();

        handler
            .Requests.Select(r => r.Uri.Query)
            .Should()
            .Equal(
                "?limit=1000&offset=0&sort=created",
                "?limit=1000&offset=0&sort=created",
                "?limit=1000&offset=1000&sort=created"
            );
    }

    private const string TwoPageRow =
        """{"threadId":"t","title":"Nova-5-old","workspace":"ws","mode":"m","provider":"p","lastUpdated":50}""";

    private ConversationListingCache NewCache() => new(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30), () => _now);

    private static Row Listed(string threadId) => new(threadId, null, null, "ws", "m", "p", 0, false);
}
