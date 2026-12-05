using System.Collections.Generic;

namespace PikaNoteAPI.Domain.Contract;

public sealed record NoteAskExtraction(bool Complete, string? Reason, IReadOnlyList<string> Chunks);

public interface INoteAskExtractor
{
    NoteAskExtraction Extract(string content, string type);
}
