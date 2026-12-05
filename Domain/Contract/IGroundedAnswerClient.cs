using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.Contract;

public sealed record NoteAskEvidence(string Source, string Title, string Text);
public sealed record GroundedAnswer(string Status, string Answer, IReadOnlyList<string> SourceIds);

public interface IGroundedAnswerClient
{
    Task<GroundedAnswer> Answer(string question, IReadOnlyList<NoteAskEvidence> evidence, CancellationToken cancellationToken);
}
