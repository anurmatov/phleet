namespace Fleet.Contracts;

/// <param name="PinnedOnDashboard">Shown in the web dashboard's pinned strip (#771). Appended, so older clients read what they always did.</param>
/// <param name="DashboardOrder">Position in that strip, ascending.</param>
/// <param name="RefreshPrompt">What an agent is asked to do when someone presses Refresh; null when the card has no refresh.</param>
/// <param name="RefreshAgent">The agent asked to refresh it; null means the card's creator.</param>
public sealed record WidgetCard(
    string Id, string Title, string? Subtitle, string Accent, string? Icon, string Layout,
    bool ReadOnly, string CreatedByAgent, DateTimeOffset UpdatedAt, WidgetPayload Payload,
    bool PinnedOnDashboard = false, int DashboardOrder = 0, string? RefreshPrompt = null, string? RefreshAgent = null);

public sealed record WidgetPayload(
    string? Value = null, string? Delta = null, double? Progress = null, IReadOnlyList<WidgetRow>? Rows = null);

public sealed record WidgetRow(
    string Label, string? Value = null, double? Progress = null, string Tone = "neutral");

public sealed record WidgetCardsResponse(IReadOnlyList<WidgetCard> Widgets);
