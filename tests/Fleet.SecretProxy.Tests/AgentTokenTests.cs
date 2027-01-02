using System.Net;
using Fleet.Shared;
using static Fleet.SecretProxy.Tests.ProxyHarness;

namespace Fleet.SecretProxy.Tests;

/// <summary>
/// Agents that share one address (#1047). Each proves which one it is with its own token, and another
/// agent's placeholder is as good as unknown to it. Every client here is 127.0.0.1.
/// </summary>
public sealed class AgentTokenTests
{
    private const string Token1 = "synthetic-agent-token-1-5e0d";
    private const string Token2 = "synthetic-agent-token-2-b719";
    private const string Elsewhere = "10.213.96.77";

    /// <summary>agent1 holds key A and agent2 key B, each by its token, and by address too when one is given.</summary>
    private static async Task<ProxyHarness> StartWithTokensAsync(string? sourceIp = null, int port = 0)
    {
        var proxy = await StartAsync(writeState: false, port: port);
        proxy.WriteState(proxy.DefaultState() with
        {
            Grants =
            [
                new("agent1", sourceIp, KeyA, SecretPlaceholders.Hash(proxy.PlaceholderA), SecretPlaceholders.Hash(Token1)),
                new("agent2", sourceIp, KeyB, SecretPlaceholders.Hash(proxy.PlaceholderB), SecretPlaceholders.Hash(Token2)),
            ],
        });
        return proxy;
    }

    private static HttpRequestMessage GetA(ProxyHarness proxy, params string[] tokens)
    {
        var request = Get($"https://{HostA}/v1/items", "Bearer " + proxy.PlaceholderA);
        foreach (var token in tokens) request.Headers.TryAddWithoutValidation(SecretProxyState.AgentTokenHeader, token);
        return request;
    }

    /// <summary>Everything the caller gets to see, without the time of day.</summary>
    private static async Task<string> SeenAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode}\n"
        + string.Join("\n", response.Headers.Concat(response.Content.Headers).Where(h => h.Key != "Date")
            .Select(h => $"{h.Key}: {string.Join(",", h.Value)}"))
        + "\n" + await response.Content.ReadAsStringAsync();

    [Theory]
    [InlineData(null)]
    [InlineData(Loopback)]
    public async Task TheHolder_GetsItsSecret_AndItsTokenGoesNoFurther(string? sourceIp)
    {
        await using var proxy = await StartWithTokensAsync(sourceIp);
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(GetA(proxy, Token1));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(proxy.Upstream.Calls);
        Assert.Equal("Bearer " + SecretA, call.Header("Authorization"));
        Assert.Null(call.Header(SecretProxyState.AgentTokenHeader));
        Assert.DoesNotContain(call.Headers.Values.SelectMany(v => v), v => v.Contains(Token1, StringComparison.Ordinal));
        Assert.Contains("agent=agent1", proxy.Logs.All);
    }

    [Fact]
    public async Task ARequestWithoutAPlaceholder_IsRelayedWithoutTheToken()
    {
        await using var proxy = await StartWithTokensAsync();
        using var client = proxy.CreateClient();
        using var request = Get($"https://{HostA}/public");
        request.Headers.TryAddWithoutValidation(SecretProxyState.AgentTokenHeader.ToLowerInvariant(), Token1);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Assert.Single(proxy.Upstream.Calls).Header(SecretProxyState.AgentTokenHeader));
    }

    [Theory]
    [InlineData(Token2)]
    [InlineData("")]
    [InlineData("synthetic-agent-token-1-5e0D")]
    [InlineData(null)]
    public async Task AnyoneElse_IsAnsweredAsIfThePlaceholderWereUnknown(string? token)
    {
        await using var proxy = await StartWithTokensAsync();
        using var client = proxy.CreateClient();
        using var unknown = await client.SendAsync(Get($"https://{HostA}/v1/items", "Bearer " + SecretPlaceholders.Create()));

        using var response = await client.SendAsync(GetA(proxy, token is null ? [] : [token]));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("secret_grant_unknown", response.Headers.GetValues(InjectingForwarder.ErrorHeader).Single());
        Assert.Equal(await SeenAsync(unknown), await SeenAsync(response));
        Assert.Empty(proxy.Upstream.Calls);
    }

    [Theory]
    [InlineData(Token1, Token2)]
    [InlineData(Token2, Token1)]
    [InlineData(Token1, Token1)]
    public async Task TwoTokensAreNone(string one, string two)
    {
        await using var proxy = await StartWithTokensAsync();
        string[] headers = [$"{SecretProxyState.AgentTokenHeader}: {one}", $"{SecretProxyState.AgentTokenHeader}: {two}"];

        Assert.StartsWith("HTTP/1.1 200", await proxy.RawAsync(HostA, HostA, "Bearer " + proxy.PlaceholderA, $"{SecretProxyState.AgentTokenHeader}: {Token1}"));
        Assert.StartsWith("HTTP/1.1 403", await proxy.RawAsync(HostA, HostA, "Bearer " + proxy.PlaceholderA, headers));
        Assert.Single(proxy.Upstream.Calls);
    }

    [Fact]
    public async Task TheHashOfATokenIsNotTheToken()
    {
        await using var proxy = await StartWithTokensAsync();
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(GetA(proxy, SecretPlaceholders.Hash(Token1)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(proxy.Upstream.Calls);
    }

    [Theory]
    [InlineData(Loopback, Token1, true)]
    [InlineData(Loopback, Token2, false)]
    [InlineData(Loopback, null, false)]
    [InlineData(Elsewhere, Token1, false)]
    [InlineData(Elsewhere, null, false)]
    public async Task AGrantWithAnAddressAndAToken_NeedsBoth(string sourceIp, string? token, bool served)
    {
        await using var proxy = await StartWithTokensAsync(sourceIp);
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(GetA(proxy, token is null ? [] : [token]));

        Assert.Equal(served ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(served ? 1 : 0, proxy.Upstream.Calls.Count);
    }

    [Fact]
    public async Task ATokenTakenOutOfTheState_IsRevoked()
    {
        await using var proxy = await StartWithTokensAsync();
        using var client = proxy.CreateClient();
        using (var before = await client.SendAsync(GetA(proxy, Token1))) Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        proxy.WriteState(proxy.DefaultState() with
        {
            Grants = [new("agent1", null, KeyA, SecretPlaceholders.Hash(proxy.PlaceholderA), SecretPlaceholders.Hash("synthetic-next-token"))],
        });

        using var old = await client.SendAsync(GetA(proxy, Token1));
        using var next = await client.SendAsync(GetA(proxy, "synthetic-next-token"));
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.OK), (old.StatusCode, next.StatusCode));
    }

    [Fact]
    public async Task NoLogLineOrAnswer_HoldsATokenOrItsHash()
    {
        await using var proxy = await StartWithTokensAsync();
        using var client = proxy.CreateClient();
        var seen = "";
        foreach (var tokens in new string[][] { [Token1], [Token2], [] })
        {
            using var response = await client.SendAsync(GetA(proxy, tokens));
            seen += await SeenAsync(response);
        }

        Assert.Contains("reason=token_mismatch", proxy.Logs.All);
        foreach (var token in new[] { Token1, Token2 })
        {
            Assert.DoesNotContain(token, seen + proxy.Logs.All);
            Assert.DoesNotContain(SecretPlaceholders.Hash(token), seen + proxy.Logs.All);
        }
        Assert.DoesNotContain(proxy.PlaceholderA, seen + proxy.Logs.All);
    }

    // ── A port that is not 443 ────────────────────────────────────────────────

    [Fact]
    public async Task OnAnotherPort_ThatPortIsAccepted_AndTheUpstreamPortIsStill443()
    {
        var port = FreePort();
        await using var proxy = await StartWithTokensAsync(port: port);
        using var client = proxy.CreateClient();
        using var request = GetA(proxy, Token1);
        request.RequestUri = new Uri($"https://{HostA}:{port}/v1/items?page=2");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(proxy.Upstream.Calls);
        Assert.Equal($"https://{HostA}/v1/items?page=2", call.Uri.AbsoluteUri);
        Assert.Equal(443, call.Uri.Port);
        Assert.DoesNotContain(port.ToString(), call.Header("Host") ?? "");
    }

    [Fact]
    public async Task OnAnotherPort_AThirdPortIsStillRefused_AndNoPortOr443IsStillAccepted()
    {
        var port = FreePort();
        await using var proxy = await StartAsync(port: port);
        var authorization = "Bearer " + proxy.PlaceholderA;

        Assert.StartsWith("HTTP/1.1 421", await proxy.RawAsync(HostA, $"{HostA}:{port + 1}", authorization));
        Assert.StartsWith("HTTP/1.1 421", await proxy.RawAsync(HostA, $"{HostB}:{port}", authorization));
        Assert.Empty(proxy.Upstream.Calls);

        Assert.StartsWith("HTTP/1.1 200", await proxy.RawAsync(HostA, HostA, authorization));
        Assert.StartsWith("HTTP/1.1 200", await proxy.RawAsync(HostA, HostA + ":443", authorization));
        Assert.All(proxy.Upstream.Calls, call => Assert.Equal($"https://{HostA}/v1/items", call.Uri.AbsoluteUri));
    }
}
