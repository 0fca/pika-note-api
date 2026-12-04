using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal sealed class SafeOpenIddictLogger<T>(
    ILoggerFactory factory, IHttpContextAccessor httpContextAccessor) : ILogger<T>
{
    private readonly ILogger _logger = factory.CreateLogger<T>();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) =>
        logLevel >= LogLevel.Warning && _logger.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        _logger.Log(logLevel, eventId,
            "OpenIddict event: TraceId={TraceId}, EventId={EventId}, FailureType={FailureType}",
            httpContextAccessor.HttpContext?.TraceIdentifier, eventId.Id, exception?.GetType().Name);
    }
}
