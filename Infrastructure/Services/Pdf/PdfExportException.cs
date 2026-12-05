using System;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed class PdfExportException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
