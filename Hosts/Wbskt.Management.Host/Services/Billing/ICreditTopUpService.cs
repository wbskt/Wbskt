using Wbskt.Infrastructure;
using Wbskt.Management.Models;
using Wbskt.Models;

namespace Wbskt.Management.Host.Services.Billing;

public interface ICreditTopUpService
{
    /// <summary>
    /// The top-ups of the workspace's account, newest first, each with what is left of it and whether it
    /// can be spent now. A workspace whose account has not been copied here yet has none.
    /// </summary>
    Task<Result<Page<CreditTopUpResponse>>> ListAsync(int workspaceId, PageRequest page, CancellationToken ct);
}
