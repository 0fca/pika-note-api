namespace PikaNoteAPI.Domain.Models.DTO;

public sealed class CreatePdfExportRequest
{
    public string? ConfirmationToken { get; set; }
}

public sealed class StorePdfExportRequest
{
    public bool AttachToNote { get; set; }
}
