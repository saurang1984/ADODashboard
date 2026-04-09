using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
    {
        services.AddSingleton<CollectorJobService>();
    })
    .Build();

await host.RunAsync();

internal sealed class CollectorFunction(CollectorJobService job, ILogger<CollectorFunction> logger)
{
    [Function("AdoMetricsCollector")]
    public async Task Run([TimerTrigger("%COLLECTOR_SCHEDULE%")] TimerInfo timerInfo)
    {
        logger.LogInformation("Collector execution started at {UtcNow}", DateTime.UtcNow);
        await job.ExecuteAsync();
        logger.LogInformation("Collector execution completed at {UtcNow}", DateTime.UtcNow);
    }
}

internal sealed class HealthFunction
{
    [Function("CollectorHealth")]
    public HttpResponseData Run([HttpTrigger(AuthorizationLevel.Function, "get", Route = "health")] HttpRequestData req)
    {
        var response = req.CreateResponse(HttpStatusCode.OK);
        response.WriteString("OK");
        return response;
    }
}

internal sealed class CollectorJobService(ILogger<CollectorJobService> logger)
{
    public async Task ExecuteAsync()
    {
        var config = AppConfig.Load();
        var processedOrganizations = 0;
        var failedOrganizations = 0;

        await using var connection = new SqlConnection(config.SqlConnectionString);
        await connection.OpenAsync();

        await DatabaseInitializer.InitializeAsync(connection);
        var repository = new SqlRepository(connection);

        var secretClient = new SecretClient(new Uri(config.KeyVaultUrl), new DefaultAzureCredential());
        var buildCache = new Dictionary<string, List<BuildRunDetails>>(StringComparer.OrdinalIgnoreCase);

        foreach (var org in config.Organizations)
        {
            try
            {
                logger.LogInformation("Processing organization: {Organization}", org.Organization);
                var secret = await secretClient.GetSecretAsync(org.PatSecretName);

                using var httpClient = AdoHttpClientFactory.Create(secret.Value.Value);
                var ado = new AzureDevOpsService(httpClient);

                var projects = await ado.GetProjectsAsync(org.Organization);
                foreach (var project in projects)
                {
                    await repository.UpsertProjectAsync(org.Organization, project.Id, project.Name);
                    var teams = await ado.GetTeamsAsync(org.Organization, project.Id);

                    foreach (var team in teams)
                    {
                        await repository.UpsertTeamAsync(org.Organization, project.Id, team.Id, team.Name);

                        try
                        {
                            var iterations = await ado.GetRecentIterationsForTeamAsync(org.Organization, project.Name, team.Name, 7);
                            if (iterations.Count == 0)
                            {
                                continue;
                            }

                            var minDate = iterations.Min(i => i.StartDate)!.Value;
                            var maxDate = iterations.Max(i => i.FinishDate)!.Value;
                            var buildCacheKey = $"{org.Organization}|{project.Name}|{minDate:O}|{maxDate:O}";

                            if (!buildCache.TryGetValue(buildCacheKey, out var projectBuilds))
                            {
                                projectBuilds = await ado.GetBuildRunsAsync(org.Organization, project.Name, minDate, maxDate);
                                buildCache[buildCacheKey] = projectBuilds;
                            }

                            foreach (var iteration in iterations)
                            {
                                await repository.UpsertIterationAsync(org.Organization, project.Id, project.Name, team.Id, team.Name, iteration);

                                var sprintWorkItems = await ado.GetSprintWorkItemsAsync(org.Organization, project.Name, team.Name, iteration.Id);
                                var details = await ado.GetWorkItemDetailsAsync(org.Organization, sprintWorkItems.Select(x => x.WorkItemId));
                                var capacity = await ado.GetTeamCapacityAsync(org.Organization, project.Name, team.Name, iteration.Id);

                                var completedItems = details.Count(IsCompleted);
                                var plannedEffort = details.Sum(GetEffortMetric);
                                var completedEffort = details.Where(IsCompleted).Sum(GetEffortMetric);
                                var remainingEffort = details.Sum(d => d.RemainingWork ?? 0);

                                var snapshot = new SprintSnapshot(
                                    org.Organization,
                                    project.Id,
                                    project.Name,
                                    team.Id,
                                    team.Name,
                                    iteration.Id,
                                    iteration.Name,
                                    iteration.Path,
                                    iteration.StartDate!.Value,
                                    iteration.FinishDate!.Value,
                                    iteration.IsCurrent,
                                    DateTime.UtcNow,
                                    capacity.TotalCapacityPerDay,
                                    capacity.TotalDaysOff,
                                    capacity.TeamMembers,
                                    details.Count,
                                    completedItems,
                                    details.Count - completedItems,
                                    plannedEffort,
                                    completedEffort,
                                    remainingEffort,
                                    completedEffort);

                                await repository.UpsertSprintSnapshotAsync(snapshot);
                                await repository.UpsertWorkItemsAsync(org.Organization, project.Id, project.Name, team.Id, team.Name, iteration.Id, details);

                                var buildsForIteration = projectBuilds
                                    .Where(b => b.FinishTimeUtc >= iteration.StartDate && b.FinishTimeUtc <= iteration.FinishDate)
                                    .ToList();

                                await repository.UpsertBuildSnapshotAsync(new BuildSnapshot(
                                    org.Organization,
                                    project.Id,
                                    project.Name,
                                    team.Id,
                                    team.Name,
                                    iteration.Id,
                                    buildsForIteration.Count,
                                    buildsForIteration.Count(b => string.Equals(b.Result, "succeeded", StringComparison.OrdinalIgnoreCase)),
                                    buildsForIteration.Count(b => string.Equals(b.Result, "failed", StringComparison.OrdinalIgnoreCase)),
                                    buildsForIteration.Count(b => string.Equals(b.Result, "partiallySucceeded", StringComparison.OrdinalIgnoreCase)),
                                    buildsForIteration.Count(b => string.Equals(b.Result, "canceled", StringComparison.OrdinalIgnoreCase)),
                                    buildsForIteration.Count(b => string.Equals(b.Status, "inProgress", StringComparison.OrdinalIgnoreCase) || string.Equals(b.Status, "notStarted", StringComparison.OrdinalIgnoreCase))));

                                await repository.UpsertBuildRunsAsync(org.Organization, project.Id, project.Name, buildsForIteration, iteration.Id);
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Error while processing team {TeamName}. Details: {ErrorMessage}", team.Name, ex.Message);
                        }
                    }
                }
                processedOrganizations++;
            }
            catch (Exception ex)
            {
                failedOrganizations++;
                logger.LogError(ex, "Error while processing organization {Organization}. Details: {ErrorMessage}", org.Organization, ex.Message);
            }
        }

        logger.LogInformation("Collector completed. Success organizations: {SuccessCount}, Failed organizations: {FailureCount}", processedOrganizations, failedOrganizations);
    }

    private static bool IsCompleted(WorkItemDetails d)
    {
        return string.Equals(d.State, "Done", StringComparison.OrdinalIgnoreCase)
               || string.Equals(d.State, "Closed", StringComparison.OrdinalIgnoreCase)
               || string.Equals(d.State, "Resolved", StringComparison.OrdinalIgnoreCase);
    }

    private static double GetEffortMetric(WorkItemDetails d) => d.StoryPoints ?? d.Effort ?? 0;
}

internal sealed class AppConfig
{
    public required string SqlConnectionString { get; init; }
    public required string KeyVaultUrl { get; init; }
    public required List<OrganizationConfig> Organizations { get; init; }

    public static AppConfig Load()
    {
        var current = Directory.GetCurrentDirectory();
        var orgFilePath = ResolveOrganizationsFilePath(current);
        Directory.CreateDirectory(Path.GetDirectoryName(orgFilePath)!);
        if (!File.Exists(orgFilePath))
        {
            File.WriteAllText(orgFilePath, "# one entry per line: organization|keyvault-secret-name\n# example: contoso|ado-pat-contoso\n");
            throw new InvalidOperationException($"Configuration file created at {orgFilePath}. Add organization and PAT secret names and run again.");
        }

        var organizations = File.ReadAllLines(orgFilePath)
            .Select(x => x.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith('#'))
            .Select(ParseOrganization)
            .ToList();

        if (organizations.Count == 0)
        {
            throw new InvalidOperationException($"No organizations configured in {orgFilePath}.");
        }

        return new AppConfig
        {
            SqlConnectionString = ResolveSqlConnectionString(),
            KeyVaultUrl = ResolveKeyVaultUrl(),
            Organizations = organizations
        };
    }

    private static string ResolveOrganizationsFilePath(string currentDirectory)
    {
        var fromEnv = Environment.GetEnvironmentVariable("ADO_METRICS_ORGS_FILE");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return Path.GetFullPath(fromEnv);
        }

        var candidates = new[]
        {
            Path.Combine(currentDirectory, "AdoMetrics.Collector", "config", "organizations.txt"),
            Path.Combine(currentDirectory, "config", "organizations.txt"),
            Path.Combine(AppContext.BaseDirectory, "config", "organizations.txt")
        };

        var existingWithData = candidates.FirstOrDefault(path =>
            File.Exists(path) &&
            File.ReadLines(path)
                .Select(line => line.Trim())
                .Any(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#')));

        if (!string.IsNullOrWhiteSpace(existingWithData))
        {
            return existingWithData;
        }

        var existing = candidates.FirstOrDefault(File.Exists);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        return candidates[0];
    }

    private static OrganizationConfig ParseOrganization(string line)
    {
        var delimiters = new[] { '|', ',', ';' };
        var split = line.Split(delimiters, 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (split.Length != 2)
        {
            throw new InvalidOperationException($"Invalid organization entry '{line}'. Expected format organization|keyvault-secret-name");
        }

        return new OrganizationConfig(split[0], split[1]);
    }

    private static string ResolveSqlConnectionString()
    {
        var fromEnv = Environment.GetEnvironmentVariable("ADO_METRICS_SQL_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        throw new InvalidOperationException("Missing required environment variable ADO_METRICS_SQL_CONNECTION_STRING.");
    }

    private static string ResolveKeyVaultUrl()
    {
        var fromEnv = Environment.GetEnvironmentVariable("ADO_METRICS_KEYVAULT_URL");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        throw new InvalidOperationException("Missing required environment variable ADO_METRICS_KEYVAULT_URL.");
    }
}

internal sealed record OrganizationConfig(string Organization, string PatSecretName);

internal static class AdoHttpClientFactory
{
    public static HttpClient Create(string pat)
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{pat}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}

internal sealed class AzureDevOpsService(HttpClient httpClient)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<List<ProjectInfo>> GetProjectsAsync(string org)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/_apis/projects?api-version=7.1-preview.4";
        var response = await GetAsync<ProjectsListResponse>(url);
        return response.Value.Select(x => new ProjectInfo(x.Id, x.Name)).ToList();
    }

    public async Task<List<TeamInfo>> GetTeamsAsync(string org, string projectId)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/_apis/projects/{Uri.EscapeDataString(projectId)}/teams?api-version=7.1-preview.3";
        var response = await GetAsync<TeamsListResponse>(url);
        return response.Value.Select(x => new TeamInfo(x.Id, x.Name)).ToList();
    }

    public async Task<List<IterationInfo>> GetRecentIterationsForTeamAsync(string org, string project, string team, int count)
    {
        var currentUrl = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(team)}/_apis/work/teamsettings/iterations?$timeframe=current&api-version=7.1-preview.1";
        var current = await GetAsync<IterationListResponse>(currentUrl);
        var currentIteration = current.Value.FirstOrDefault();
        if (currentIteration is null)
        {
            return [];
        }

        var allUrl = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(team)}/_apis/work/teamsettings/iterations?api-version=7.1-preview.1";
        var all = await GetAsync<IterationListResponse>(allUrl);

        var eligible = all.Value
            .Where(x => x.Attributes?.StartDate is not null && x.Attributes?.FinishDate is not null)
            .OrderByDescending(x => x.Attributes!.StartDate)
            .ToList();

        var index = eligible.FindIndex(x => x.Id == currentIteration.Id);
        if (index < 0)
        {
            return [MapIteration(currentIteration, true)];
        }

        return eligible
            .Skip(index)
            .Take(count)
            .Select(x => MapIteration(x, x.Id == currentIteration.Id))
            .ToList();
    }

    public async Task<List<SprintWorkItemRef>> GetSprintWorkItemsAsync(string org, string project, string team, string iterationId)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(team)}/_apis/work/teamsettings/iterations/{Uri.EscapeDataString(iterationId)}/workitems?api-version=7.1-preview.1";
        var response = await GetAsync<IterationWorkItemsResponse>(url);
        return response.WorkItemRelations
            .Where(x => x.Target is not null)
            .Select(x => new SprintWorkItemRef(x.Target!.Id))
            .ToList();
    }

    public async Task<List<WorkItemDetails>> GetWorkItemDetailsAsync(string org, IEnumerable<int> ids)
    {
        var distinctIds = ids.Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return [];
        }

        var results = new List<WorkItemDetails>();
        const int batchSize = 200;

        for (var i = 0; i < distinctIds.Count; i += batchSize)
        {
            var batch = distinctIds.Skip(i).Take(batchSize);
            var idCsv = string.Join(',', batch);
            var fields = string.Join(',',
            [
                "System.Id",
                "System.Title",
                "System.WorkItemType",
                "System.State",
                "System.AssignedTo",
                "System.CreatedDate",
                "System.ChangedDate",
                "Microsoft.VSTS.Scheduling.StoryPoints",
                "Microsoft.VSTS.Scheduling.Effort",
                "Microsoft.VSTS.Scheduling.RemainingWork",
                "Microsoft.VSTS.Common.ClosedDate"
            ]);

            var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/_apis/wit/workitems?ids={idCsv}&fields={Uri.EscapeDataString(fields)}&api-version=7.1-preview.3";
            var response = await GetAsync<WorkItemsBatchResponse>(url);
            results.AddRange(response.Value.Select(MapWorkItem));
        }

        return results;
    }

    public async Task<CapacitySummary> GetTeamCapacityAsync(string org, string project, string team, string iterationId)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(team)}/_apis/work/teamsettings/iterations/{Uri.EscapeDataString(iterationId)}/capacities?api-version=7.1-preview.2";
        var response = await GetAsync<CapacityListResponse>(url);

        var members = response.Value.Count;
        var totalCapacityPerDay = response.Value.Sum(x => x.Activities.Sum(a => a.CapacityPerDay));
        var totalDaysOff = response.Value.Sum(x => x.DaysOff.Count);

        return new CapacitySummary(totalCapacityPerDay, totalDaysOff, members);
    }

    public async Task<List<BuildRunDetails>> GetBuildRunsAsync(string org, string project, DateTime minDateUtc, DateTime maxDateUtc)
    {
        var results = new List<BuildRunDetails>();
        string? continuationToken = null;

        do
        {
            var urlBuilder = new StringBuilder();
            urlBuilder.Append($"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/build/builds?");
            urlBuilder.Append($"minTime={Uri.EscapeDataString(minDateUtc.ToString("O", CultureInfo.InvariantCulture))}&");
            urlBuilder.Append($"maxTime={Uri.EscapeDataString(maxDateUtc.ToString("O", CultureInfo.InvariantCulture))}&");
            urlBuilder.Append("$top=200&queryOrder=finishTimeDescending&api-version=7.1-preview.7");

            if (!string.IsNullOrWhiteSpace(continuationToken))
            {
                urlBuilder.Append($"&continuationToken={Uri.EscapeDataString(continuationToken)}");
            }

            using var response = await SendWithRetryAsync(() => httpClient.GetAsync(urlBuilder.ToString()));
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                throw new InvalidOperationException($"Build API failed ({(int)response.StatusCode}): {errorBody}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            var payload = await JsonSerializer.DeserializeAsync<BuildListResponse>(stream, JsonOptions);
            if (payload?.Value is { Count: > 0 })
            {
                results.AddRange(payload.Value.Select(MapBuildRun));
            }

            continuationToken = response.Headers.TryGetValues("x-ms-continuationtoken", out var values)
                ? values.FirstOrDefault()
                : null;
        }
        while (!string.IsNullOrWhiteSpace(continuationToken));

        return results;
    }

    private async Task<T> GetAsync<T>(string url)
    {
        using var response = await SendWithRetryAsync(() => httpClient.GetAsync(url));
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Request failed ({(int)response.StatusCode}) for {url}. {body}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync();
        var data = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions);
        return data ?? throw new InvalidOperationException($"Unable to deserialize response for {url}");
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(Func<Task<HttpResponseMessage>> send)
    {
        const int maxAttempts = 5;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var response = await send();
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            if (response.StatusCode != HttpStatusCode.TooManyRequests
                && (int)response.StatusCode < 500)
            {
                return response;
            }

            if (attempt == maxAttempts)
            {
                return response;
            }

            var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
            response.Dispose();
            await Task.Delay(delay);
        }

        throw new InvalidOperationException("Unreachable retry branch.");
    }

    private static IterationInfo MapIteration(IterationDto dto, bool isCurrent)
    {
        return new IterationInfo(
            dto.Id,
            dto.Name,
            dto.Path,
            dto.Attributes?.StartDate,
            dto.Attributes?.FinishDate,
            isCurrent);
    }

    private static WorkItemDetails MapWorkItem(WorkItemDto dto)
    {
        var fields = dto.Fields;
        return new WorkItemDetails(
            GetInt(fields, "System.Id") ?? dto.Id,
            GetString(fields, "System.Title") ?? string.Empty,
            GetString(fields, "System.WorkItemType") ?? string.Empty,
            GetString(fields, "System.State") ?? string.Empty,
            GetAssignedTo(fields),
            GetDate(fields, "System.CreatedDate") ?? DateTime.UtcNow,
            GetDate(fields, "System.ChangedDate") ?? DateTime.UtcNow,
            GetDate(fields, "Microsoft.VSTS.Common.ClosedDate"),
            GetDouble(fields, "Microsoft.VSTS.Scheduling.StoryPoints"),
            GetDouble(fields, "Microsoft.VSTS.Scheduling.Effort"),
            GetDouble(fields, "Microsoft.VSTS.Scheduling.RemainingWork"));
    }

    private static BuildRunDetails MapBuildRun(BuildDto dto)
    {
        return new BuildRunDetails(
            dto.Id,
            dto.BuildNumber,
            dto.Definition?.Id ?? 0,
            dto.Definition?.Name ?? string.Empty,
            dto.Status ?? string.Empty,
            dto.Result ?? string.Empty,
            dto.QueueTime ?? DateTime.MinValue,
            dto.StartTime,
            dto.FinishTime,
            dto.SourceBranch,
            dto.RequestedFor?.DisplayName);
    }

    private static string? GetString(Dictionary<string, JsonElement> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            _ => value.ToString()
        };
    }

    private static int? GetInt(Dictionary<string, JsonElement> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => null
        };
    }

    private static double? GetDouble(Dictionary<string, JsonElement> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(value.GetString(), out var number) => number,
            _ => null
        };
    }

    private static DateTime? GetDate(Dictionary<string, JsonElement> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String when DateTime.TryParse(value.GetString(), out var date) => date,
            _ => null
        };
    }

    private static string? GetAssignedTo(Dictionary<string, JsonElement> fields)
    {
        if (!fields.TryGetValue("System.AssignedTo", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("displayName", out var displayName))
            {
                return displayName.GetString();
            }

            if (value.TryGetProperty("uniqueName", out var uniqueName))
            {
                return uniqueName.GetString();
            }
        }

        return value.ToString();
    }
}

internal sealed class SqlRepository(SqlConnection connection)
{
    public async Task UpsertProjectAsync(string organization, string projectId, string projectName)
    {
        const string sql = @"
MERGE Projects AS target
USING (SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId
WHEN MATCHED THEN UPDATE SET ProjectName = source.ProjectName
WHEN NOT MATCHED THEN INSERT (Organization, ProjectId, ProjectName)
VALUES (source.Organization, source.ProjectId, source.ProjectName);";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@org", organization);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@projectName", projectName);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertTeamAsync(string organization, string projectId, string teamId, string teamName)
    {
        const string sql = @"
MERGE Teams AS target
USING (SELECT @org AS Organization, @projectId AS ProjectId, @teamId AS TeamId, @teamName AS TeamName) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.TeamId = source.TeamId
WHEN MATCHED THEN UPDATE SET TeamName = source.TeamName
WHEN NOT MATCHED THEN INSERT (Organization, ProjectId, TeamId, TeamName)
VALUES (source.Organization, source.ProjectId, source.TeamId, source.TeamName);";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@org", organization);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@teamId", teamId);
        cmd.Parameters.AddWithValue("@teamName", teamName);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertIterationAsync(string organization, string projectId, string projectName, string teamId, string teamName, IterationInfo iteration)
    {
        const string sql = @"
MERGE Iterations AS target
USING (
    SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName, @teamId AS TeamId, @teamName AS TeamName,
           @iterationId AS IterationId, @iterationName AS IterationName, @iterationPath AS IterationPath,
           @startDate AS StartDate, @finishDate AS FinishDate, @isCurrent AS IsCurrent, @extractedAt AS ExtractedAtUtc
) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.TeamId = source.TeamId AND target.IterationId = source.IterationId
WHEN MATCHED THEN UPDATE SET
    ProjectName = source.ProjectName,
    TeamName = source.TeamName,
    IterationName = source.IterationName,
    IterationPath = source.IterationPath,
    StartDate = source.StartDate,
    FinishDate = source.FinishDate,
    IsCurrent = source.IsCurrent,
    ExtractedAtUtc = source.ExtractedAtUtc
WHEN NOT MATCHED THEN INSERT
    (Organization, ProjectId, ProjectName, TeamId, TeamName, IterationId, IterationName, IterationPath, StartDate, FinishDate, IsCurrent, ExtractedAtUtc)
VALUES
    (source.Organization, source.ProjectId, source.ProjectName, source.TeamId, source.TeamName, source.IterationId, source.IterationName, source.IterationPath, source.StartDate, source.FinishDate, source.IsCurrent, source.ExtractedAtUtc);";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@org", organization);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@projectName", projectName);
        cmd.Parameters.AddWithValue("@teamId", teamId);
        cmd.Parameters.AddWithValue("@teamName", teamName);
        cmd.Parameters.AddWithValue("@iterationId", iteration.Id);
        cmd.Parameters.AddWithValue("@iterationName", iteration.Name);
        cmd.Parameters.AddWithValue("@iterationPath", iteration.Path);
        cmd.Parameters.AddWithValue("@startDate", iteration.StartDate!.Value);
        cmd.Parameters.AddWithValue("@finishDate", iteration.FinishDate!.Value);
        cmd.Parameters.AddWithValue("@isCurrent", iteration.IsCurrent);
        cmd.Parameters.AddWithValue("@extractedAt", DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertSprintSnapshotAsync(SprintSnapshot snapshot)
    {
        const string sql = @"
MERGE SprintSnapshots AS target
USING (
    SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName, @teamId AS TeamId, @teamName AS TeamName,
           @iterationId AS IterationId, @iterationName AS IterationName, @iterationPath AS IterationPath,
           @startDate AS StartDate, @finishDate AS FinishDate, @isCurrent AS IsCurrent, @extractedAtUtc AS ExtractedAtUtc,
           @capacityPerDay AS CapacityPerDay, @totalDaysOff AS TotalDaysOff, @teamMembers AS TeamMembers,
           @plannedWorkItems AS PlannedWorkItems, @completedWorkItems AS CompletedWorkItems, @remainingWorkItems AS RemainingWorkItems,
           @plannedEffort AS PlannedEffort, @completedEffort AS CompletedEffort, @remainingEffort AS RemainingEffort, @velocity AS Velocity
) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.TeamId = source.TeamId AND target.IterationId = source.IterationId
WHEN MATCHED THEN UPDATE SET
    ProjectName = source.ProjectName,
    TeamName = source.TeamName,
    IterationName = source.IterationName,
    IterationPath = source.IterationPath,
    StartDate = source.StartDate,
    FinishDate = source.FinishDate,
    IsCurrent = source.IsCurrent,
    ExtractedAtUtc = source.ExtractedAtUtc,
    CapacityPerDay = source.CapacityPerDay,
    TotalDaysOff = source.TotalDaysOff,
    TeamMembers = source.TeamMembers,
    PlannedWorkItems = source.PlannedWorkItems,
    CompletedWorkItems = source.CompletedWorkItems,
    RemainingWorkItems = source.RemainingWorkItems,
    PlannedEffort = source.PlannedEffort,
    CompletedEffort = source.CompletedEffort,
    RemainingEffort = source.RemainingEffort,
    Velocity = source.Velocity
WHEN NOT MATCHED THEN INSERT
    (Organization, ProjectId, ProjectName, TeamId, TeamName, IterationId, IterationName, IterationPath, StartDate, FinishDate, IsCurrent, ExtractedAtUtc, CapacityPerDay, TotalDaysOff, TeamMembers, PlannedWorkItems, CompletedWorkItems, RemainingWorkItems, PlannedEffort, CompletedEffort, RemainingEffort, Velocity)
VALUES
    (source.Organization, source.ProjectId, source.ProjectName, source.TeamId, source.TeamName, source.IterationId, source.IterationName, source.IterationPath, source.StartDate, source.FinishDate, source.IsCurrent, source.ExtractedAtUtc, source.CapacityPerDay, source.TotalDaysOff, source.TeamMembers, source.PlannedWorkItems, source.CompletedWorkItems, source.RemainingWorkItems, source.PlannedEffort, source.CompletedEffort, source.RemainingEffort, source.Velocity);";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@org", snapshot.Organization);
        cmd.Parameters.AddWithValue("@projectId", snapshot.ProjectId);
        cmd.Parameters.AddWithValue("@projectName", snapshot.ProjectName);
        cmd.Parameters.AddWithValue("@teamId", snapshot.TeamId);
        cmd.Parameters.AddWithValue("@teamName", snapshot.TeamName);
        cmd.Parameters.AddWithValue("@iterationId", snapshot.IterationId);
        cmd.Parameters.AddWithValue("@iterationName", snapshot.IterationName);
        cmd.Parameters.AddWithValue("@iterationPath", snapshot.IterationPath);
        cmd.Parameters.AddWithValue("@startDate", snapshot.StartDate);
        cmd.Parameters.AddWithValue("@finishDate", snapshot.FinishDate);
        cmd.Parameters.AddWithValue("@isCurrent", snapshot.IsCurrent);
        cmd.Parameters.AddWithValue("@extractedAtUtc", snapshot.ExtractedAtUtc);
        cmd.Parameters.AddWithValue("@capacityPerDay", snapshot.CapacityPerDay);
        cmd.Parameters.AddWithValue("@totalDaysOff", snapshot.TotalDaysOff);
        cmd.Parameters.AddWithValue("@teamMembers", snapshot.TeamMembers);
        cmd.Parameters.AddWithValue("@plannedWorkItems", snapshot.PlannedWorkItems);
        cmd.Parameters.AddWithValue("@completedWorkItems", snapshot.CompletedWorkItems);
        cmd.Parameters.AddWithValue("@remainingWorkItems", snapshot.RemainingWorkItems);
        cmd.Parameters.AddWithValue("@plannedEffort", snapshot.PlannedEffort);
        cmd.Parameters.AddWithValue("@completedEffort", snapshot.CompletedEffort);
        cmd.Parameters.AddWithValue("@remainingEffort", snapshot.RemainingEffort);
        cmd.Parameters.AddWithValue("@velocity", snapshot.Velocity);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertWorkItemsAsync(string organization, string projectId, string projectName, string teamId, string teamName, string iterationId, List<WorkItemDetails> workItems)
    {
        const string sql = @"
MERGE WorkItems AS target
USING (
    SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName, @teamId AS TeamId, @teamName AS TeamName,
           @iterationId AS IterationId, @workItemId AS WorkItemId, @title AS Title, @workItemType AS WorkItemType, @state AS State,
           @assignedTo AS AssignedTo, @createdDate AS CreatedDate, @changedDate AS ChangedDate, @closedDate AS ClosedDate,
           @storyPoints AS StoryPoints, @effort AS Effort, @remainingWork AS RemainingWork
) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.TeamId = source.TeamId AND target.IterationId = source.IterationId AND target.WorkItemId = source.WorkItemId
WHEN MATCHED THEN UPDATE SET
    ProjectName = source.ProjectName,
    TeamName = source.TeamName,
    Title = source.Title,
    WorkItemType = source.WorkItemType,
    State = source.State,
    AssignedTo = source.AssignedTo,
    CreatedDate = source.CreatedDate,
    ChangedDate = source.ChangedDate,
    ClosedDate = source.ClosedDate,
    StoryPoints = source.StoryPoints,
    Effort = source.Effort,
    RemainingWork = source.RemainingWork
WHEN NOT MATCHED THEN INSERT
    (Organization, ProjectId, ProjectName, TeamId, TeamName, IterationId, WorkItemId, Title, WorkItemType, State, AssignedTo, CreatedDate, ChangedDate, ClosedDate, StoryPoints, Effort, RemainingWork)
VALUES
    (source.Organization, source.ProjectId, source.ProjectName, source.TeamId, source.TeamName, source.IterationId, source.WorkItemId, source.Title, source.WorkItemType, source.State, source.AssignedTo, source.CreatedDate, source.ChangedDate, source.ClosedDate, source.StoryPoints, source.Effort, source.RemainingWork);";

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        foreach (var item in workItems)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("@org", organization);
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@projectName", projectName);
            cmd.Parameters.AddWithValue("@teamId", teamId);
            cmd.Parameters.AddWithValue("@teamName", teamName);
            cmd.Parameters.AddWithValue("@iterationId", iterationId);
            cmd.Parameters.AddWithValue("@workItemId", item.Id);
            cmd.Parameters.AddWithValue("@title", item.Title);
            cmd.Parameters.AddWithValue("@workItemType", item.WorkItemType);
            cmd.Parameters.AddWithValue("@state", item.State);
            cmd.Parameters.AddWithValue("@assignedTo", (object?)item.AssignedTo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@createdDate", item.CreatedDate);
            cmd.Parameters.AddWithValue("@changedDate", item.ChangedDate);
            cmd.Parameters.AddWithValue("@closedDate", item.ClosedDate.HasValue ? item.ClosedDate.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@storyPoints", item.StoryPoints.HasValue ? item.StoryPoints.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@effort", item.Effort.HasValue ? item.Effort.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@remainingWork", item.RemainingWork.HasValue ? item.RemainingWork.Value : DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    public async Task UpsertBuildSnapshotAsync(BuildSnapshot snapshot)
    {
        const string sql = @"
MERGE BuildSnapshots AS target
USING (
    SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName, @teamId AS TeamId, @teamName AS TeamName,
           @iterationId AS IterationId, @totalBuilds AS TotalBuilds, @succeededBuilds AS SucceededBuilds, @failedBuilds AS FailedBuilds,
           @partialBuilds AS PartialBuilds, @canceledBuilds AS CanceledBuilds, @runningBuilds AS RunningBuilds
) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.TeamId = source.TeamId AND target.IterationId = source.IterationId
WHEN MATCHED THEN UPDATE SET
    ProjectName = source.ProjectName,
    TeamName = source.TeamName,
    TotalBuilds = source.TotalBuilds,
    SucceededBuilds = source.SucceededBuilds,
    FailedBuilds = source.FailedBuilds,
    PartialBuilds = source.PartialBuilds,
    CanceledBuilds = source.CanceledBuilds,
    RunningBuilds = source.RunningBuilds
WHEN NOT MATCHED THEN INSERT
    (Organization, ProjectId, ProjectName, TeamId, TeamName, IterationId, TotalBuilds, SucceededBuilds, FailedBuilds, PartialBuilds, CanceledBuilds, RunningBuilds)
VALUES
    (source.Organization, source.ProjectId, source.ProjectName, source.TeamId, source.TeamName, source.IterationId, source.TotalBuilds, source.SucceededBuilds, source.FailedBuilds, source.PartialBuilds, source.CanceledBuilds, source.RunningBuilds);";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@org", snapshot.Organization);
        cmd.Parameters.AddWithValue("@projectId", snapshot.ProjectId);
        cmd.Parameters.AddWithValue("@projectName", snapshot.ProjectName);
        cmd.Parameters.AddWithValue("@teamId", snapshot.TeamId);
        cmd.Parameters.AddWithValue("@teamName", snapshot.TeamName);
        cmd.Parameters.AddWithValue("@iterationId", snapshot.IterationId);
        cmd.Parameters.AddWithValue("@totalBuilds", snapshot.TotalBuilds);
        cmd.Parameters.AddWithValue("@succeededBuilds", snapshot.SucceededBuilds);
        cmd.Parameters.AddWithValue("@failedBuilds", snapshot.FailedBuilds);
        cmd.Parameters.AddWithValue("@partialBuilds", snapshot.PartialBuilds);
        cmd.Parameters.AddWithValue("@canceledBuilds", snapshot.CanceledBuilds);
        cmd.Parameters.AddWithValue("@runningBuilds", snapshot.RunningBuilds);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertBuildRunsAsync(string organization, string projectId, string projectName, List<BuildRunDetails> builds, string iterationId)
    {
        const string sql = @"
MERGE BuildRuns AS target
USING (
    SELECT @org AS Organization, @projectId AS ProjectId, @projectName AS ProjectName, @buildId AS BuildId,
           @buildNumber AS BuildNumber, @definitionId AS DefinitionId, @definitionName AS DefinitionName,
           @status AS Status, @result AS Result, @queueTimeUtc AS QueueTimeUtc, @startTimeUtc AS StartTimeUtc,
           @finishTimeUtc AS FinishTimeUtc, @sourceBranch AS SourceBranch, @requestedFor AS RequestedFor, @iterationId AS IterationId
) AS source
ON target.Organization = source.Organization AND target.ProjectId = source.ProjectId AND target.BuildId = source.BuildId
WHEN MATCHED THEN UPDATE SET
    ProjectName = source.ProjectName,
    BuildNumber = source.BuildNumber,
    DefinitionId = source.DefinitionId,
    DefinitionName = source.DefinitionName,
    Status = source.Status,
    Result = source.Result,
    QueueTimeUtc = source.QueueTimeUtc,
    StartTimeUtc = source.StartTimeUtc,
    FinishTimeUtc = source.FinishTimeUtc,
    SourceBranch = source.SourceBranch,
    RequestedFor = source.RequestedFor,
    IterationId = source.IterationId
WHEN NOT MATCHED THEN INSERT
    (Organization, ProjectId, ProjectName, BuildId, BuildNumber, DefinitionId, DefinitionName, Status, Result, QueueTimeUtc, StartTimeUtc, FinishTimeUtc, SourceBranch, RequestedFor, IterationId)
VALUES
    (source.Organization, source.ProjectId, source.ProjectName, source.BuildId, source.BuildNumber, source.DefinitionId, source.DefinitionName, source.Status, source.Result, source.QueueTimeUtc, source.StartTimeUtc, source.FinishTimeUtc, source.SourceBranch, source.RequestedFor, source.IterationId);";

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        foreach (var build in builds)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("@org", organization);
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@projectName", projectName);
            cmd.Parameters.AddWithValue("@buildId", build.BuildId);
            cmd.Parameters.AddWithValue("@buildNumber", build.BuildNumber);
            cmd.Parameters.AddWithValue("@definitionId", build.DefinitionId);
            cmd.Parameters.AddWithValue("@definitionName", build.DefinitionName);
            cmd.Parameters.AddWithValue("@status", build.Status);
            cmd.Parameters.AddWithValue("@result", build.Result);
            cmd.Parameters.AddWithValue("@queueTimeUtc", build.QueueTimeUtc);
            cmd.Parameters.AddWithValue("@startTimeUtc", build.StartTimeUtc.HasValue ? build.StartTimeUtc.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@finishTimeUtc", build.FinishTimeUtc.HasValue ? build.FinishTimeUtc.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@sourceBranch", (object?)build.SourceBranch ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@requestedFor", (object?)build.RequestedFor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@iterationId", iterationId);
            await cmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}

internal static class DatabaseInitializer
{
    public static async Task InitializeAsync(SqlConnection connection)
    {
        var commands = new[]
        {
            @"IF OBJECT_ID('dbo.Projects', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Projects (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        CONSTRAINT PK_Projects PRIMARY KEY (Organization, ProjectId)
    );
END",
            @"IF OBJECT_ID('dbo.Teams', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Teams (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        TeamId NVARCHAR(200) NOT NULL,
        TeamName NVARCHAR(400) NOT NULL,
        CONSTRAINT PK_Teams PRIMARY KEY (Organization, ProjectId, TeamId)
    );
END",
            @"IF OBJECT_ID('dbo.Iterations', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Iterations (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        TeamId NVARCHAR(200) NOT NULL,
        TeamName NVARCHAR(400) NOT NULL,
        IterationId NVARCHAR(200) NOT NULL,
        IterationName NVARCHAR(400) NOT NULL,
        IterationPath NVARCHAR(500) NOT NULL,
        StartDate DATETIME2 NOT NULL,
        FinishDate DATETIME2 NOT NULL,
        IsCurrent BIT NOT NULL,
        ExtractedAtUtc DATETIME2 NOT NULL,
        CONSTRAINT PK_Iterations PRIMARY KEY (Organization, ProjectId, TeamId, IterationId)
    );
END",
            @"IF OBJECT_ID('dbo.SprintSnapshots', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.SprintSnapshots (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        TeamId NVARCHAR(200) NOT NULL,
        TeamName NVARCHAR(400) NOT NULL,
        IterationId NVARCHAR(200) NOT NULL,
        IterationName NVARCHAR(400) NOT NULL,
        IterationPath NVARCHAR(500) NOT NULL,
        StartDate DATETIME2 NOT NULL,
        FinishDate DATETIME2 NOT NULL,
        IsCurrent BIT NOT NULL,
        ExtractedAtUtc DATETIME2 NOT NULL,
        CapacityPerDay FLOAT NOT NULL,
        TotalDaysOff FLOAT NOT NULL,
        TeamMembers INT NOT NULL,
        PlannedWorkItems INT NOT NULL,
        CompletedWorkItems INT NOT NULL,
        RemainingWorkItems INT NOT NULL,
        PlannedEffort FLOAT NOT NULL,
        CompletedEffort FLOAT NOT NULL,
        RemainingEffort FLOAT NOT NULL,
        Velocity FLOAT NOT NULL,
        CONSTRAINT PK_SprintSnapshots PRIMARY KEY (Organization, ProjectId, TeamId, IterationId)
    );
END",
            @"IF OBJECT_ID('dbo.WorkItems', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkItems (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        TeamId NVARCHAR(200) NOT NULL,
        TeamName NVARCHAR(400) NOT NULL,
        IterationId NVARCHAR(200) NOT NULL,
        WorkItemId INT NOT NULL,
        Title NVARCHAR(1000) NOT NULL,
        WorkItemType NVARCHAR(200) NOT NULL,
        State NVARCHAR(200) NOT NULL,
        AssignedTo NVARCHAR(500) NULL,
        CreatedDate DATETIME2 NOT NULL,
        ChangedDate DATETIME2 NOT NULL,
        ClosedDate DATETIME2 NULL,
        StoryPoints FLOAT NULL,
        Effort FLOAT NULL,
        RemainingWork FLOAT NULL,
        CONSTRAINT PK_WorkItems PRIMARY KEY (Organization, ProjectId, TeamId, IterationId, WorkItemId)
    );
END",
            @"IF OBJECT_ID('dbo.BuildSnapshots', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BuildSnapshots (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        TeamId NVARCHAR(200) NOT NULL,
        TeamName NVARCHAR(400) NOT NULL,
        IterationId NVARCHAR(200) NOT NULL,
        TotalBuilds INT NOT NULL,
        SucceededBuilds INT NOT NULL,
        FailedBuilds INT NOT NULL,
        PartialBuilds INT NOT NULL,
        CanceledBuilds INT NOT NULL,
        RunningBuilds INT NOT NULL,
        CONSTRAINT PK_BuildSnapshots PRIMARY KEY (Organization, ProjectId, TeamId, IterationId)
    );
END",
            @"IF OBJECT_ID('dbo.BuildRuns', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BuildRuns (
        Organization NVARCHAR(200) NOT NULL,
        ProjectId NVARCHAR(200) NOT NULL,
        ProjectName NVARCHAR(400) NOT NULL,
        BuildId INT NOT NULL,
        BuildNumber NVARCHAR(300) NOT NULL,
        DefinitionId INT NOT NULL,
        DefinitionName NVARCHAR(400) NOT NULL,
        Status NVARCHAR(100) NOT NULL,
        Result NVARCHAR(100) NULL,
        QueueTimeUtc DATETIME2 NOT NULL,
        StartTimeUtc DATETIME2 NULL,
        FinishTimeUtc DATETIME2 NULL,
        SourceBranch NVARCHAR(500) NULL,
        RequestedFor NVARCHAR(500) NULL,
        IterationId NVARCHAR(200) NULL,
        CONSTRAINT PK_BuildRuns PRIMARY KEY (Organization, ProjectId, BuildId)
    );
END",
            @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SprintSnapshots_Filter' AND object_id = OBJECT_ID('dbo.SprintSnapshots'))
CREATE INDEX IX_SprintSnapshots_Filter ON dbo.SprintSnapshots(Organization, ProjectId, TeamId, IterationId, StartDate, FinishDate);",
            @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkItems_Filter' AND object_id = OBJECT_ID('dbo.WorkItems'))
CREATE INDEX IX_WorkItems_Filter ON dbo.WorkItems(Organization, ProjectId, TeamId, IterationId);",
            @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkItems_StateType' AND object_id = OBJECT_ID('dbo.WorkItems'))
CREATE INDEX IX_WorkItems_StateType ON dbo.WorkItems(State, WorkItemType);",
            @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BuildSnapshots_Filter' AND object_id = OBJECT_ID('dbo.BuildSnapshots'))
CREATE INDEX IX_BuildSnapshots_Filter ON dbo.BuildSnapshots(Organization, ProjectId, TeamId, IterationId);",
            @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BuildRuns_FinishTime' AND object_id = OBJECT_ID('dbo.BuildRuns'))
CREATE INDEX IX_BuildRuns_FinishTime ON dbo.BuildRuns(Organization, ProjectId, FinishTimeUtc);"
        };

        foreach (var commandText in commands)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = commandText;
            await cmd.ExecuteNonQueryAsync();
        }
    }
}

internal sealed record IterationInfo(string Id, string Name, string Path, DateTime? StartDate, DateTime? FinishDate, bool IsCurrent);
internal sealed record ProjectInfo(string Id, string Name);
internal sealed record TeamInfo(string Id, string Name);
internal sealed record SprintWorkItemRef(int WorkItemId);
internal sealed record WorkItemDetails(
    int Id,
    string Title,
    string WorkItemType,
    string State,
    string? AssignedTo,
    DateTime CreatedDate,
    DateTime ChangedDate,
    DateTime? ClosedDate,
    double? StoryPoints,
    double? Effort,
    double? RemainingWork);

internal sealed record CapacitySummary(double TotalCapacityPerDay, double TotalDaysOff, int TeamMembers);

internal sealed record SprintSnapshot(
    string Organization,
    string ProjectId,
    string ProjectName,
    string TeamId,
    string TeamName,
    string IterationId,
    string IterationName,
    string IterationPath,
    DateTime StartDate,
    DateTime FinishDate,
    bool IsCurrent,
    DateTime ExtractedAtUtc,
    double CapacityPerDay,
    double TotalDaysOff,
    int TeamMembers,
    int PlannedWorkItems,
    int CompletedWorkItems,
    int RemainingWorkItems,
    double PlannedEffort,
    double CompletedEffort,
    double RemainingEffort,
    double Velocity);

internal sealed record BuildSnapshot(
    string Organization,
    string ProjectId,
    string ProjectName,
    string TeamId,
    string TeamName,
    string IterationId,
    int TotalBuilds,
    int SucceededBuilds,
    int FailedBuilds,
    int PartialBuilds,
    int CanceledBuilds,
    int RunningBuilds);

internal sealed record BuildRunDetails(
    int BuildId,
    string BuildNumber,
    int DefinitionId,
    string DefinitionName,
    string Status,
    string Result,
    DateTime QueueTimeUtc,
    DateTime? StartTimeUtc,
    DateTime? FinishTimeUtc,
    string? SourceBranch,
    string? RequestedFor);

internal sealed class ProjectsListResponse
{
    public List<ProjectDto> Value { get; init; } = [];
}

internal sealed class ProjectDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
}

internal sealed class TeamsListResponse
{
    public List<TeamDto> Value { get; init; } = [];
}

internal sealed class TeamDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
}

internal sealed class IterationListResponse
{
    public List<IterationDto> Value { get; init; } = [];
}

internal sealed class IterationDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public IterationAttributesDto? Attributes { get; init; }
}

internal sealed class IterationAttributesDto
{
    public DateTime? StartDate { get; init; }
    public DateTime? FinishDate { get; init; }
}

internal sealed class IterationWorkItemsResponse
{
    public List<WorkItemRelationDto> WorkItemRelations { get; init; } = [];
}

internal sealed class WorkItemRelationDto
{
    public WorkItemTargetDto? Target { get; init; }
}

internal sealed class WorkItemTargetDto
{
    public int Id { get; init; }
}

internal sealed class WorkItemsBatchResponse
{
    public List<WorkItemDto> Value { get; init; } = [];
}

internal sealed class WorkItemDto
{
    public int Id { get; init; }
    public Dictionary<string, JsonElement> Fields { get; init; } = [];
}

internal sealed class CapacityListResponse
{
    public List<CapacityMemberDto> Value { get; init; } = [];
}

internal sealed class CapacityMemberDto
{
    public List<CapacityActivityDto> Activities { get; init; } = [];
    public List<CapacityDayOffDto> DaysOff { get; init; } = [];
}

internal sealed class CapacityActivityDto
{
    public double CapacityPerDay { get; init; }
}

internal sealed class CapacityDayOffDto
{
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
}

internal sealed class BuildListResponse
{
    public List<BuildDto> Value { get; init; } = [];
}

internal sealed class BuildDto
{
    public int Id { get; init; }
    public string BuildNumber { get; init; } = string.Empty;
    public BuildDefinitionDto? Definition { get; init; }
    public string? Status { get; init; }
    public string? Result { get; init; }
    public DateTime? QueueTime { get; init; }
    public DateTime? StartTime { get; init; }
    public DateTime? FinishTime { get; init; }
    public string? SourceBranch { get; init; }
    public BuildRequestedForDto? RequestedFor { get; init; }
}

internal sealed class BuildDefinitionDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
}

internal sealed class BuildRequestedForDto
{
    public string? DisplayName { get; init; }
}
