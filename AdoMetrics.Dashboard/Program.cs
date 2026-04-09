using AdoMetrics.Dashboard.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();

var metricsConnectionString = ResolveConnectionString(builder.Configuration);
builder.Services.AddSingleton(new DashboardDataService(metricsConnectionString));
builder.Services.AddHealthChecks().AddCheck("metrics-sql", () =>
{
    try
    {
        using var connection = new SqlConnection(metricsConnectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        cmd.ExecuteScalar();
        return HealthCheckResult.Healthy();
    }
    catch (Exception ex)
    {
        return HealthCheckResult.Unhealthy("Unable to connect to metrics SQL database.", ex);
    }
});

static string ResolveConnectionString(ConfigurationManager configuration)
{
    var fromEnv = Environment.GetEnvironmentVariable("ADO_METRICS_SQL_CONNECTION_STRING");
    if (!string.IsNullOrWhiteSpace(fromEnv))
    {
        return fromEnv;
    }

    var fromConfig = configuration.GetConnectionString("MetricsDatabase")
        ?? configuration["MetricsDatabaseConnectionString"];

    if (!string.IsNullOrWhiteSpace(fromConfig))
    {
        return fromConfig;
    }

    throw new InvalidOperationException("Missing SQL connection string. Set ADO_METRICS_SQL_CONNECTION_STRING or ConnectionStrings:MetricsDatabase.");
}

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapHealthChecks("/health");
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
