using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using AdoMetrics.Dashboard.Models;
using AdoMetrics.Dashboard.Services;

namespace AdoMetrics.Dashboard.Controllers;

public class HomeController : Controller
{
    private readonly DashboardDataService _dashboardDataService;

    public HomeController(DashboardDataService dashboardDataService)
    {
        _dashboardDataService = dashboardDataService;
    }

    public async Task<IActionResult> Index([FromQuery] DashboardFilter filter)
    {
        var model = await _dashboardDataService.GetDashboardAsync(filter);
        return View(model);
    }

    public IActionResult Privacy()
    {
        return View();
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
