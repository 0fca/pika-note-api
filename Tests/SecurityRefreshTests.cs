using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Infrastructure.Services.Security;
using Xunit;

namespace PikaNoteAPI.Tests;

public class SecurityRefreshTests
{
    [Theory]
    [InlineData(true, 503)]
    [InlineData(false, 401)]
    public async Task RefreshPreservesCookiesDuringOutage(bool unavailable, int expectedStatus)
    {
        var service = DispatchProxy.Create<ISecurityService, NotesProxy>();
        ((NotesProxy)(object)service).Handler = (_, args) =>
        {
            Assert.Equal("expired-token", args![0]);
            Assert.Equal("refresh-token", args[1]);
            return Task.FromResult(unavailable
                ? TokenValidationResult.Unavailable()
                : TokenValidationResult.Failure());
        };
        var controller = new SecurityController(new ConfigurationBuilder().Build(), service,
            NullLogger<SecurityController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers.Cookie = ".AspNet.Identity=expired-token; .AspNet.Identity.Refresh=refresh-token";

        var result = await controller.Refresh();

        Assert.Equal(expectedStatus, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult>(result).StatusCode);
        Assert.Equal(!unavailable, controller.Response.Headers.ContainsKey("Set-Cookie"));
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(503, true)]
    public async Task GatewayFailuresAreClassifiedWithoutPassingTheAccessCookie(int status, bool unavailable)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/Identity/Gateway/Refresh", (HttpContext context) =>
        {
            Assert.False(context.Request.Cookies.ContainsKey(".AspNet.Identity"));
            Assert.Equal("refresh-token", context.Request.Cookies[".AspNet.Identity.Refresh"]);
            return Results.StatusCode(status);
        });
        await app.StartAsync();
        var service = CreateService(app.Urls.Single());

        var result = await service.RefreshTokenAsync("malformed-access-token", "refresh-token");

        Assert.False(result.IsValid);
        Assert.Equal(unavailable, result.IsUnavailable);
    }

    [Fact]
    public async Task SuccessfulGatewayRefreshDoesNotRequireAValidAccessToken()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/Identity/Gateway/Refresh", (HttpContext context) =>
        {
            Assert.False(context.Request.Cookies.ContainsKey(".AspNet.Identity"));
            context.Response.Cookies.Append(".AspNet.Identity", "new-access-token");
            context.Response.Cookies.Append(".AspNet.Identity.Refresh", "new-refresh-token");
            return Results.Ok();
        });
        await app.StartAsync();
        var service = CreateService(app.Urls.Single());

        var result = await service.RefreshTokenAsync("malformed-access-token", "refresh-token");

        Assert.True(result.IsValid);
        Assert.Equal("new-access-token", result.NewAccessToken);
        Assert.Equal("new-refresh-token", result.NewRefreshToken);
    }

    private static SecurityService CreateService(string address)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PikaCore"] = address,
            ["ConnectionStrings:PikaCoreAPI"] = "https://core.test/Api/v1"
        }).Build();
        return new SecurityService(configuration, NullLogger<SecurityService>.Instance, null!);
    }
}
