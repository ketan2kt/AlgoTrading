using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TradingSystem.Api.Controllers;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.IntegrationTests;

public sealed class SwingOpportunityEndpointTests
{
    [Fact]
    public void ResearchEndpointIsBoundedAdminOnlyAndRequiresAntiforgery()
    {
        var type = typeof(SwingOpportunityController);
        Assert.Equal("Administrator", Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()).Roles);
        Assert.Equal("diagnostics", Assert.Single(type.GetCustomAttributes(typeof(EnableRateLimitingAttribute), true).Cast<EnableRateLimitingAttribute>()).PolicyName);
        var method = type.GetMethod(nameof(SwingOpportunityController.Scan))!;
        Assert.NotEmpty(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), true));
        Assert.Equal(2_000_000L, Assert.Single(method.CustomAttributes, a => a.AttributeType == typeof(RequestSizeLimitAttribute)).ConstructorArguments[0].Value);
        Assert.Single(type.GetConstructors());
        Assert.Equal(typeof(TimeProvider), Assert.Single(type.GetConstructors()[0].GetParameters()).ParameterType);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(16, true)]
    public void CurrentUnfinishedDailyCandleCannotBeScanned(int hour, bool allowed)
    {
        var date = new DateOnly(2026, 11, 27);
        var controller = Create(hour);
        var result = controller.Scan(new("NIFTY", date, [], []));
        if (allowed) Assert.IsType<OkObjectResult>(result.Result);
        else Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl);
    }

    [Fact]
    public void InvalidFutureOversizedAndNullObservationsReturnBadRequest()
    {
        var controller = Create(16); var date = new DateOnly(2026, 11, 27);
        Assert.IsType<BadRequestObjectResult>(controller.Scan(new("NIFTY", date.AddDays(1), [], [])).Result);
        Assert.IsType<BadRequestObjectResult>(controller.Scan(new("NIFTY", date, [null!], [])).Result);
        Assert.IsType<BadRequestObjectResult>(controller.Scan(new("OTHER", date, [], [])).Result);
        Assert.IsType<BadRequestObjectResult>(controller.Scan(new("NIFTY", date, [], [], new SwingPriceBar[10001])).Result);
    }

    private static SwingOpportunityController Create(int hour) => new(new Clock(new(2026, 11, 27, hour, 0, 0, TimeSpan.FromHours(5.5))))
    { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
