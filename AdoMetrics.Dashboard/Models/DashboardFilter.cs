namespace AdoMetrics.Dashboard.Models;

public sealed class DashboardFilter
{
    public string? Organization { get; init; }
    public string? ProjectId { get; init; }
    public string? TeamId { get; init; }
    public string? IterationId { get; init; }
    public DateTime? FromDate { get; init; }
    public DateTime? ToDate { get; init; }
}
