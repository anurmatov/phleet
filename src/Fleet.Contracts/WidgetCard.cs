using System.Text.Json.Serialization;

namespace Fleet.Contracts;

/// <param name="PinnedOnDashboard">Shown in the web dashboard's pinned strip (#771). Appended, so older clients read what they always did.</param>
/// <param name="DashboardOrder">Position in that strip, ascending.</param>
/// <param name="RefreshPrompt">What an agent is asked to do when someone presses Refresh; null when the card has no refresh.</param>
/// <param name="RefreshAgent">The agent asked to refresh it; null means the card's creator.</param>
public sealed record WidgetCard(
    string Id, string Title, string? Subtitle, string Accent, string? Icon, string Layout,
    bool ReadOnly, string CreatedByAgent, DateTimeOffset UpdatedAt, WidgetPayload Payload,
    bool PinnedOnDashboard = false, int DashboardOrder = 0, string? RefreshPrompt = null, string? RefreshAgent = null);

/// <summary>
/// The four after <paramref name="Rows"/> (#992) are left out when null, so every other card reads as it always
/// did. A client that does not know them shows <paramref name="Rows"/>, or <paramref name="Value"/> without rows.
/// </summary>
/// <param name="Sparkline">A small trend line, for any layout.</param>
/// <param name="SparklineTone">Its tone; null means the card's accent.</param>
/// <param name="Segments">One bar split by share, for any layout.</param>
/// <param name="Table">The body of a <c>table</c> card.</param>
public sealed record WidgetPayload(
    string? Value = null, string? Delta = null, double? Progress = null, IReadOnlyList<WidgetRow>? Rows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<double>? Sparkline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SparklineTone = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WidgetSegment>? Segments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WidgetTable? Table = null);

public sealed record WidgetRow(
    string Label, string? Value = null, double? Progress = null, string Tone = "neutral");

/// <param name="Value">Positive; what counts is its share of all segments.</param>
/// <param name="Accent">One of the card accents; null lets the client pick.</param>
public sealed record WidgetSegment(
    string Label, double Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Accent = null);

public sealed record WidgetTable(IReadOnlyList<WidgetTableColumn> Columns, IReadOnlyList<WidgetTableRow> Rows);

public sealed record WidgetTableColumn(string Label, string Align = "left");

/// <param name="Cells">One per column.</param>
public sealed record WidgetTableRow(IReadOnlyList<string> Cells, string Tone = "neutral");

public sealed record WidgetCardsResponse(IReadOnlyList<WidgetCard> Widgets);
