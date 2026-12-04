using System;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public sealed class AttachmentRequestException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
