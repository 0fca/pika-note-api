# M2.1 shared lexical retrieval

POST /notes/ask/evidence uses exactly the existing NoteAsk request shape and caller authentication/role/bucket policies. Enable with NoteAsk__SharedEvidenceEnabled=true (disabled by default). It returns { evidence: [{source,noteId,title,text}], retrievalComplete } with at most four verified sanitized excerpts and the existing evidence byte budget. No model or tools are invoked. The caller must send a current user bearer token accepted by Pika Note; never use service credentials to bypass bucket authorization. The original /notes/ask contract remains unchanged.

The existing note mutation/read indexing, bounded synchronization and verification remain authoritative. No new note index or schema is introduced. Test actual identity audience and scopes, access revocation, masked content, and original NoteAsk regression suite before deployment.
