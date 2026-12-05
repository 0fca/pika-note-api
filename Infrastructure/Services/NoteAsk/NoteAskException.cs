using System;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed class NoteAskException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
