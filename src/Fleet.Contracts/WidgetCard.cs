namespace Fleet.Contracts;

public sealed record WidgetCard(
    string Id, string Title, string? Subtitle, string Accent, string? Icon, string Layout,
    bool ReadOnly, string CreatedByAgent, DateTimeOffset UpdatedAt, WidgetPayload Payload);

public sealed record WidgetPayload(
    string? Value = null, string? Delta = null, double? Progress = null, IReadOnlyList<WidgetRow>? Rows = null);

public sealed record WidgetRow(
    string Label, string? Value = null, double? Progress = null, string Tone = "neutral");

public sealed record WidgetCardsResponse(IReadOnlyList<WidgetCard> Widgets);
