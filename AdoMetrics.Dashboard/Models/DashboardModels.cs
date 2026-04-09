namespace AdoMetrics.Dashboard.Models;

public sealed class DashboardIndexViewModel
{
    public required DashboardFilter Filter { get; init; }
    public required FilterOptions Filters { get; init; }
    public required ExecutiveKpi Executive { get; init; }
    public required List<SprintTrendPoint> VelocityTrend { get; init; }
    public required List<DistributionItem> WorkItemStates { get; init; }
    public required List<DistributionItem> WorkItemTypes { get; init; }
    public required List<TeamMetricItem> TopTeamsByVelocity { get; init; }
    public required List<TeamMetricItem> TeamsWithRemainingWork { get; init; }
    public required List<CapacityComparisonItem> CapacityVsCompleted { get; init; }
    public required List<BuildTrendItem> BuildTrend { get; init; }
    public required List<DrilldownItem> Drilldown { get; init; }
    public required string ExecutiveSummary { get; init; }
}

public sealed class FilterOptions
{
    public required List<NamedOption> Organizations { get; init; }
    public required List<NamedOption> Projects { get; init; }
    public required List<NamedOption> Teams { get; init; }
    public required List<NamedOption> Iterations { get; init; }
}

public sealed record NamedOption(string Value, string Label);

public sealed class ExecutiveKpi
{
    public int TotalOrganizations { get; init; }
    public int TotalProjects { get; init; }
    public int TotalTeams { get; init; }
    public int ActiveSprints { get; init; }
    public int TotalWorkItemsCurrentSprint { get; init; }
    public int CompletedWorkItemsCurrentSprint { get; init; }
    public int RemainingWorkItemsCurrentSprint { get; init; }
    public double AverageVelocity { get; init; }
    public double CapacityVsVelocityPercent { get; init; }
}

public sealed record SprintTrendPoint(string SprintLabel, double Velocity);
public sealed record DistributionItem(string Label, int Value);
public sealed record TeamMetricItem(string TeamPath, double Value);
public sealed record CapacityComparisonItem(string TeamPath, double Capacity, double Completed);
public sealed record BuildTrendItem(string SprintLabel, int Success, int Failed, int Total);
public sealed record DrilldownItem(string Organization, string Project, string Team, string Iteration, double Velocity, int RemainingWorkItems, int BuildFailures);
