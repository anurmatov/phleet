using System.Text.Json;

namespace Fleet.Temporal.Mcp;

/// <summary>
/// Whether the operator has set <c>manageAllSchedules</c> for an agent (#670). True lifts only the
/// schedule tools' owner and self-target checks: tool grants and namespaces are decided elsewhere.
/// </summary>
public interface IScheduleManagerLookup
{
    /// <summary>False unless the orchestrator answers true. Any failure is false.</summary>
    Task<bool> ManagesAllSchedulesAsync(string agent, CancellationToken cancellationToken = default);
}

/// <summary>Reads the switch from the orchestrator's agent config, on every call; nothing is cached.</summary>
public sealed class OrchestratorScheduleManagerLookup(
    IHttpClientFactory httpClientFactory,
    ILogger<OrchestratorScheduleManagerLookup> logger) : IScheduleManagerLookup
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<bool> ManagesAllSchedulesAsync(string agent, CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);
            var client = httpClientFactory.CreateClient("orchestrator");
            using var response = await client.GetAsync($"api/agents/{Uri.EscapeDataString(agent)}/config", cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("manageAllSchedules lookup for {Agent} answered {Status}; treated as false",
                    agent, (int)response.StatusCode);
                return false;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cts.Token);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cts.Token);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("manageAllSchedules", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            logger.LogWarning("manageAllSchedules lookup for {Agent} failed ({Error}); treated as false",
                agent, ex.GetType().Name);
            return false;
        }
    }
}
