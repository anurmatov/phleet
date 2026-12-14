namespace Fleet.Orchestrator.Data;

public sealed class WidgetCardEntity
{
    public required string Id { get; init; }
    public required string CreatedByAgent { get; init; }
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string Accent { get; set; } = "blue";
    public string? Icon { get; set; }
    public string Layout { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}
