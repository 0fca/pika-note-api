using System;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed class PdfExportOptions
{
    public string Directory { get; set; } = "App_Data/pdf-exports";
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(1);
    public int MaxContentBytes { get; set; } = 2 * 1024 * 1024;
    public int MaxPdfBytes { get; set; } = 20 * 1024 * 1024;
    public int MaxConcurrentGeneration { get; set; } = 2;
    public TimeSpan GenerationTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
