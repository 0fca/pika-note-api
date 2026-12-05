using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed class PdfExportCleanupService(PdfArtifactStore artifacts,
    ILogger<PdfExportCleanupService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await artifacts.Sweep(startup: true, cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(artifacts.Options.SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await artifacts.Sweep(cancellationToken: stoppingToken); }
                catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
                {
                    logger.LogError("PDF cleanup could not enumerate storage: FailureType={FailureType}",
                        exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
