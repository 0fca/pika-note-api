using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Infrastructure.Services.Security;

public interface ISecurityService
{
    public Task ConfigureAccessToken(string token, IEnumerable<Claim> claims);
    public Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> guids);
    public Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> guids,
        CancellationToken cancellationToken) => HasNotesAccess(token, guids).WaitAsync(cancellationToken);
    public Task<TokenValidationResult> RefreshTokenAsync(string? identityCookie, string? refreshCookie);
}