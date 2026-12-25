using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fleet.Shared.Push;

namespace Fleet.Orchestrator.Services.Push;

/// <summary>
/// Sends notifications to a stateless <c>Fleet.PushRelay</c> instance (#872).
/// </summary>
/// <remarks>
/// Only HTTP <c>200</c> with <c>{"status":"accepted"}</c> counts as <see cref="ApnsOutcome.Accepted"/>,
/// and only HTTP <c>410</c> with an allowlisted JSON <c>reason</c> counts as
/// <see cref="ApnsOutcome.Unregistered"/>. Every other response or error maps to
/// <see cref="ApnsOutcome.Failed"/> so healthy device registrations are never pruned by a proxy or
/// relay outage.
/// </remarks>
public sealed class RelayPushClient : IApnsClient
{
    public const string HttpClientName = "push-relay";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    public RelayPushClient(HttpClient http, Uri relayBaseUri)
    {
        _http = http;
        _endpoint = BuildEndpointUri(relayBaseUri);
    }

    internal static Uri BuildEndpointUri(Uri relayBaseUri)
    {
        var trimmed = relayBaseUri.AbsoluteUri.TrimEnd('/');
        if (trimmed.EndsWith("/v1/push", StringComparison.OrdinalIgnoreCase))
            return new Uri(trimmed, UriKind.Absolute);
        return new Uri(trimmed + "/v1/push", UriKind.Absolute);
    }

    public async Task<ApnsResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct)
    {
        if (!ApnsClient.IsDeviceToken(deviceToken))
            return new ApnsResult(ApnsOutcome.Unregistered, "malformed_token");

        PushRelayRequest payload;
        try
        {
            payload = PushRelayContract.FromPushMessage(deviceToken, message);
        }
        catch (ArgumentException)
        {
            return new ApnsResult(ApnsOutcome.Failed, "unsupported_kind");
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, PushRelayContract.JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new ApnsResult(ApnsOutcome.Failed, "transport");
        }

        using (response)
        {
            var (statusField, reason) = await ReadResponseFieldsAsync(response, ct);

            if (response.StatusCode == HttpStatusCode.OK
                && string.Equals(statusField, PushRelayContract.AcceptedStatus, StringComparison.Ordinal))
            {
                return new ApnsResult(ApnsOutcome.Accepted);
            }

            if (response.StatusCode == HttpStatusCode.Gone
                && reason is not null
                && PushRelayContract.UnregisteredReasons.Contains(reason))
            {
                return new ApnsResult(ApnsOutcome.Unregistered, reason);
            }

            return new ApnsResult(ApnsOutcome.Failed, reason ?? ((int)response.StatusCode).ToString());
        }
    }

    private static async Task<(string? Status, string? Reason)> ReadResponseFieldsAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);

            string? status = null;
            if (doc.RootElement.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String)
                status = s.GetString();

            string? reason = null;
            if (doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String)
            {
                var candidate = r.GetString();
                if (candidate is { Length: > 0 and <= 64 } && candidate.All(char.IsAsciiLetterOrDigit))
                    reason = candidate;
            }

            return (status, reason);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or InvalidOperationException)
        {
            return (null, null);
        }
    }
}
