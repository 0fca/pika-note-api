using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Filters;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public class PikaCoreAuthorizeAttribute : TypeFilterAttribute
{
    public PikaCoreAuthorizeAttribute() : base(typeof(PikaCoreAuthorizationFilter))
    {}
}

public class PikaCoreAuthorizationFilter : IAsyncAuthorizationFilter
{
    private readonly ISecurityService _securityService;
    private readonly ILogger<PikaCoreAuthorizationFilter> _logger;

    public PikaCoreAuthorizationFilter(ISecurityService securityService, ILogger<PikaCoreAuthorizationFilter> logger)
    {
        _securityService = securityService;
        _logger = logger;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var identityCookie = context.HttpContext.Request.Cookies[".AspNet.Identity"];

        var result = await _securityService.CheckTokenValidityAsync(identityCookie);
        if (!result.IsValid)
        {
            _logger.LogWarning(
                "PikaCore authorization failed. Identity cookie present: {CookiePresent}; validation service unavailable: {Unavailable}.",
                !string.IsNullOrEmpty(identityCookie), result.IsUnavailable);
            context.Result = result.IsUnavailable ? new StatusCodeResult(503) : new UnauthorizedResult();
        }
    }
}
