using AdoMetrics.Dashboard.Models;
using Microsoft.Data.SqlClient;

namespace AdoMetrics.Dashboard.Services;

public sealed class DashboardDataService(string connectionString)
{
    public async Task<DashboardIndexViewModel> GetDashboardAsync(DashboardFilter filter)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var options = await LoadFilterOptionsAsync(connection, filter);
        var where = BuildWhere(filter, "s");

        var executive = await LoadExecutiveAsync(connection, where);
        var velocityTrend = await LoadVelocityTrendAsync(connection, where);
        var states = await LoadWorkItemStateDistributionAsync(connection, where);
        var types = await LoadWorkItemTypeDistributionAsync(connection, where);
        var topTeams = await LoadTopTeamsByVelocityAsync(connection, where);
        var remaining = await LoadTeamsWithRemainingWorkAsync(connection, where);
        var capacity = await LoadCapacityVsCompletedAsync(connection, where);
        var buildTrend = await LoadBuildTrendAsync(connection, where);
        var drilldown = await LoadDrilldownAsync(connection, where);
        var summary = BuildExecutiveSummary(executive, topTeams, remaining);

        return new DashboardIndexViewModel
        {
            Filter = filter,
            Filters = options,
            Executive = executive,
            VelocityTrend = velocityTrend,
            WorkItemStates = states,
            WorkItemTypes = types,
            TopTeamsByVelocity = topTeams,
            TeamsWithRemainingWork = remaining,
            CapacityVsCompleted = capacity,
            BuildTrend = buildTrend,
            Drilldown = drilldown,
            ExecutiveSummary = summary
        };
    }

    private static DashboardIndexViewModel EmptyDashboard(DashboardFilter filter, string message)
    {
        return new DashboardIndexViewModel
        {
            Filter = filter,
            Filters = new FilterOptions
            {
                Organizations = [],
                Projects = [],
                Teams = [],
                Iterations = []
            },
            Executive = new ExecutiveKpi(),
            VelocityTrend = [],
            WorkItemStates = [],
            WorkItemTypes = [],
            TopTeamsByVelocity = [],
            TeamsWithRemainingWork = [],
            CapacityVsCompleted = [],
            BuildTrend = [],
            Drilldown = [],
            ExecutiveSummary = message
        };
    }

    private static async Task<FilterOptions> LoadFilterOptionsAsync(SqlConnection connection, DashboardFilter filter)
    {
        var orgs = await ReadOptionsAsync(connection, "SELECT DISTINCT Organization AS Value, Organization AS Label FROM SprintSnapshots ORDER BY Organization");

        var projectsSql = "SELECT DISTINCT ProjectId AS Value, ProjectName AS Label FROM SprintSnapshots WHERE (@org IS NULL OR Organization = @org) ORDER BY ProjectName";
        var projects = await ReadOptionsAsync(connection, projectsSql, [new SqlParameter("@org", (object?)filter.Organization ?? DBNull.Value)]);

        var teamsSql = "SELECT DISTINCT TeamId AS Value, TeamName AS Label FROM SprintSnapshots WHERE (@org IS NULL OR Organization = @org) AND (@projectId IS NULL OR ProjectId = @projectId) ORDER BY TeamName";
        var teams = await ReadOptionsAsync(connection, teamsSql,
        [
            new SqlParameter("@org", (object?)filter.Organization ?? DBNull.Value),
            new SqlParameter("@projectId", (object?)filter.ProjectId ?? DBNull.Value)
        ]);

        var iterationsSql = @"
SELECT IterationId AS Value,
       CONCAT(MAX(IterationName), ' (', CONVERT(varchar(10), MAX(StartDate), 23), ')') AS Label
FROM SprintSnapshots
WHERE (@org IS NULL OR Organization = @org)
  AND (@projectId IS NULL OR ProjectId = @projectId)
  AND (@teamId IS NULL OR TeamId = @teamId)
GROUP BY IterationId
ORDER BY MAX(StartDate) DESC;";

        var iterations = await ReadOptionsAsync(connection, iterationsSql,
        [
            new SqlParameter("@org", (object?)filter.Organization ?? DBNull.Value),
            new SqlParameter("@projectId", (object?)filter.ProjectId ?? DBNull.Value),
            new SqlParameter("@teamId", (object?)filter.TeamId ?? DBNull.Value)
        ]);

        return new FilterOptions
        {
            Organizations = orgs,
            Projects = projects,
            Teams = teams,
            Iterations = iterations
        };
    }

    private static async Task<List<NamedOption>> ReadOptionsAsync(SqlConnection connection, string sql, params SqlParameter[] parameters)
    {
        var result = new List<NamedOption>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var parameter in parameters)
        {
            cmd.Parameters.Add(parameter);
        }

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new NamedOption(reader.GetString(0), reader.GetString(1)));
        }

        return result;
    }

    private static string BuildWhere(DashboardFilter filter, string alias)
    {
        var parts = new List<string>();
        var prefix = string.IsNullOrWhiteSpace(alias) ? string.Empty : alias + ".";

        if (!string.IsNullOrWhiteSpace(filter.Organization))
        {
            parts.Add($"{prefix}Organization = {EscapeSql(filter.Organization)}");
        }
        if (!string.IsNullOrWhiteSpace(filter.ProjectId))
        {
            parts.Add($"{prefix}ProjectId = {EscapeSql(filter.ProjectId)}");
        }

        if (!string.IsNullOrWhiteSpace(filter.TeamId))
        {
            parts.Add($"{prefix}TeamId = {EscapeSql(filter.TeamId)}");
        }

        if (!string.IsNullOrWhiteSpace(filter.IterationId))
        {
            parts.Add($"{prefix}IterationId = {EscapeSql(filter.IterationId)}");
        }

        if (filter.FromDate.HasValue)
        {
            parts.Add($"{prefix}StartDate >= {EscapeSql(filter.FromDate.Value.ToString("O"))}");
        }

        if (filter.ToDate.HasValue)
        {
            parts.Add($"{prefix}FinishDate <= {EscapeSql(filter.ToDate.Value.ToString("O"))}");
        }

        return parts.Count == 0 ? "1=1" : string.Join(" AND ", parts);
    }

    private static string EscapeSql(string value) => $"'{value.Replace("'", "''")}'";

    private static async Task<ExecutiveKpi> LoadExecutiveAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT
    COUNT(DISTINCT Organization) AS TotalOrganizations,
    COUNT(DISTINCT ProjectId) AS TotalProjects,
    COUNT(DISTINCT TeamId) AS TotalTeams,
    COUNT(DISTINCT CASE WHEN IsCurrent = 1 THEN CONCAT(Organization, '|', ProjectId, '|', TeamId, '|', IterationId) END) AS ActiveSprints,
    COALESCE(SUM(CASE WHEN IsCurrent = 1 THEN PlannedWorkItems ELSE 0 END), 0) AS TotalWorkItems,
    COALESCE(SUM(CASE WHEN IsCurrent = 1 THEN CompletedWorkItems ELSE 0 END), 0) AS CompletedWorkItems,
    COALESCE(SUM(CASE WHEN IsCurrent = 1 THEN RemainingWorkItems ELSE 0 END), 0) AS RemainingWorkItems,
    COALESCE(AVG(Velocity), 0) AS AverageVelocity,
    COALESCE((SUM(CASE WHEN IsCurrent = 1 THEN CompletedEffort ELSE 0 END) / NULLIF(SUM(CASE WHEN IsCurrent = 1 THEN CapacityPerDay ELSE 0 END), 0)) * 100.0, 0) AS CapacityVsVelocityPercent
FROM SprintSnapshots s
WHERE {where};";
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return new ExecutiveKpi
            {
                TotalOrganizations = reader.GetInt32(0),
                TotalProjects = reader.GetInt32(1),
                TotalTeams = reader.GetInt32(2),
                ActiveSprints = reader.GetInt32(3),
                TotalWorkItemsCurrentSprint = reader.GetInt32(4),
                CompletedWorkItemsCurrentSprint = reader.GetInt32(5),
                RemainingWorkItemsCurrentSprint = reader.GetInt32(6),
                AverageVelocity = reader.GetDouble(7),
                CapacityVsVelocityPercent = reader.GetDouble(8)
            };
        }

        return new ExecutiveKpi();
    }

    private static async Task<List<SprintTrendPoint>> LoadVelocityTrendAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT CONCAT(IterationName, ' ', CONVERT(varchar(10), StartDate, 23)) AS SprintLabel,
       AVG(Velocity) AS Velocity
FROM SprintSnapshots s
WHERE {where}
GROUP BY IterationId, IterationName, StartDate
ORDER BY StartDate;";
        var list = new List<SprintTrendPoint>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new SprintTrendPoint(reader.GetString(0), reader.GetDouble(1)));
        }

        return list;
    }

    private static async Task<List<DistributionItem>> LoadWorkItemStateDistributionAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT w.State, COUNT(1) AS Cnt
FROM WorkItems w
JOIN SprintSnapshots s ON s.Organization = w.Organization AND s.ProjectId = w.ProjectId AND s.TeamId = w.TeamId AND s.IterationId = w.IterationId
WHERE {where}
GROUP BY w.State
ORDER BY Cnt DESC;";
        return await LoadDistributionAsync(connection, sql);
    }

    private static async Task<List<DistributionItem>> LoadWorkItemTypeDistributionAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT w.WorkItemType, COUNT(1) AS Cnt
FROM WorkItems w
JOIN SprintSnapshots s ON s.Organization = w.Organization AND s.ProjectId = w.ProjectId AND s.TeamId = w.TeamId AND s.IterationId = w.IterationId
WHERE {where}
GROUP BY w.WorkItemType
ORDER BY Cnt DESC;";
        return await LoadDistributionAsync(connection, sql);
    }

    private static async Task<List<DistributionItem>> LoadDistributionAsync(SqlConnection connection, string sql)
    {
        var list = new List<DistributionItem>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new DistributionItem(reader.GetString(0), reader.GetInt32(1)));
        }

        return list;
    }

    private static async Task<List<TeamMetricItem>> LoadTopTeamsByVelocityAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT TOP 10 CONCAT(s.Organization, ' / ', s.ProjectName, ' / ', s.TeamName) AS TeamPath,
       AVG(Velocity) AS Value
FROM SprintSnapshots s
WHERE {where}
GROUP BY s.Organization, s.ProjectName, s.TeamName
ORDER BY Value DESC;";
        return await LoadTeamMetricListAsync(connection, sql);
    }

    private static async Task<List<TeamMetricItem>> LoadTeamsWithRemainingWorkAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT TOP 10 CONCAT(s.Organization, ' / ', s.ProjectName, ' / ', s.TeamName) AS TeamPath,
       SUM(RemainingWorkItems) AS Value
FROM SprintSnapshots s
WHERE {where}
GROUP BY s.Organization, s.ProjectName, s.TeamName
ORDER BY Value DESC;";
        return await LoadTeamMetricListAsync(connection, sql);
    }

    private static async Task<List<TeamMetricItem>> LoadTeamMetricListAsync(SqlConnection connection, string sql)
    {
        var result = new List<TeamMetricItem>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var rawValue = reader.GetValue(1);
            var value = rawValue switch
            {
                double d => d,
                float f => f,
                decimal m => (double)m,
                int i => i,
                long l => l,
                short s => s,
                byte b => b,
                _ => Convert.ToDouble(rawValue)
            };

            result.Add(new TeamMetricItem(reader.GetString(0), value));
        }

        return result;
    }

    private static async Task<List<CapacityComparisonItem>> LoadCapacityVsCompletedAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT TOP 15 CONCAT(s.Organization, ' / ', s.ProjectName, ' / ', s.TeamName) AS TeamPath,
       SUM(CapacityPerDay) AS Capacity,
       SUM(CompletedEffort) AS Completed
FROM SprintSnapshots s
WHERE {where}
GROUP BY s.Organization, s.ProjectName, s.TeamName
ORDER BY Capacity DESC;";
        var result = new List<CapacityComparisonItem>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new CapacityComparisonItem(reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2)));
        }

        return result;
    }

    private static async Task<List<BuildTrendItem>> LoadBuildTrendAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT CONCAT(s.IterationName, ' ', CONVERT(varchar(10), s.StartDate, 23)) AS SprintLabel,
       SUM(b.SucceededBuilds) AS Success,
       SUM(b.FailedBuilds) AS Failed,
       SUM(b.TotalBuilds) AS Total
FROM BuildSnapshots b
JOIN SprintSnapshots s ON s.Organization = b.Organization AND s.ProjectId = b.ProjectId AND s.TeamId = b.TeamId AND s.IterationId = b.IterationId
WHERE {where}
GROUP BY b.IterationId, s.IterationName, s.StartDate
ORDER BY s.StartDate;";
        var result = new List<BuildTrendItem>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new BuildTrendItem(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        return result;
    }

    private static async Task<List<DrilldownItem>> LoadDrilldownAsync(SqlConnection connection, string where)
    {
        var sql = $@"
SELECT TOP 250 s.Organization,
       s.ProjectName,
       s.TeamName,
       s.IterationName,
       s.Velocity,
       s.RemainingWorkItems,
       COALESCE(b.FailedBuilds, 0)
FROM SprintSnapshots s
LEFT JOIN BuildSnapshots b ON b.Organization = s.Organization AND b.ProjectId = s.ProjectId AND b.TeamId = s.TeamId AND b.IterationId = s.IterationId
WHERE {where}
ORDER BY s.Organization, s.ProjectName, s.TeamName, s.StartDate DESC;";
        var result = new List<DrilldownItem>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new DrilldownItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetDouble(4),
                reader.GetInt32(5),
                reader.GetInt32(6)));
        }

        return result;
    }

    private static string BuildExecutiveSummary(ExecutiveKpi kpi, List<TeamMetricItem> topTeams, List<TeamMetricItem> remainingTeams)
    {
        var bestTeam = topTeams.FirstOrDefault()?.TeamPath ?? "N/A";
        var riskTeam = remainingTeams.FirstOrDefault()?.TeamPath ?? "N/A";
        return $"Tracking {kpi.TotalOrganizations} organizations, {kpi.TotalProjects} projects and {kpi.TotalTeams} teams. Active sprint work items: {kpi.TotalWorkItemsCurrentSprint}, completed: {kpi.CompletedWorkItemsCurrentSprint}, remaining: {kpi.RemainingWorkItemsCurrentSprint}. Avg velocity is {kpi.AverageVelocity:N1}. Capacity utilization is {kpi.CapacityVsVelocityPercent:N1}%. Top velocity team: {bestTeam}. Highest remaining work team: {riskTeam}.";
    }
}
