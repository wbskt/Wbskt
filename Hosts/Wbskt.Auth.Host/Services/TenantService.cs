using Wbskt.Infrastructure.Security;
using Microsoft.Data.SqlClient;
using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Models;
using Wbskt.Auth.Host.Providers;
using Wbskt.Auth.Host.Services.Email;
using Wbskt.EventBus.Abstractions;
using Wbskt.Events.Auth;
using Wbskt.Infrastructure;
using Wbskt.Models;

namespace Wbskt.Auth.Host.Services;

internal sealed class TenantService : ITenantService
{
    private const string DefaultWorkspaceName = "Default Workspace";

    private static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// One answer for every way an invitation can fail to redeem. An unknown token, an expired one
    /// and one addressed to a different account are indistinguishable, so a token holder cannot use
    /// the endpoint to learn anything about invitations that are not theirs.
    /// </summary>
    private static readonly Error InvalidInvitation = SqlGuardErrors.InvalidInvitation;

    private readonly WorkspaceCreatedOutbox _workspaceCreated;
    private readonly ITenantProvider _tenants;
    private readonly IAccessControlProvider _accessControl;
    private readonly IEventBus _eventBus;
    private readonly IAuthMailer _mailer;
    private readonly ILogger<TenantService> _logger;
    private readonly TenantAnnouncer _announcer;
    private readonly ITenantLimits _limits;
    private readonly TimeProvider _time;

    public TenantService(
        ITenantProvider tenants,
        IAccessControlProvider accessControl,
        IEventBus eventBus,
        IAuthMailer mailer,
        ILogger<TenantService> logger,
        ITenantLimits limits,
        TenantAnnouncer announcer,
        TimeProvider time,
        WorkspaceCreatedOutbox workspaceCreated)
    {
        _time = time;
        _limits = limits;
        _workspaceCreated = workspaceCreated;
        _tenants = tenants;
        _accessControl = accessControl;
        _eventBus = eventBus;
        _mailer = mailer;
        _logger = logger;
        _announcer = announcer;
    }

    public async Task<Result<IReadOnlyCollection<TenantMembershipResponse>>> GetTenantsForUserAsync(int callerId, CancellationToken cancellationToken = default)
    {
        return await GuardAsync("GetTenantsForUser", async () =>
        {
            var tenants = await _tenants.GetTenantsForUserAsync(callerId, cancellationToken);
            var access = (await _accessControl.GetTenantAccessForUserAsync(callerId, cancellationToken)).ToLookup(a => a.TenantId);
            return (IReadOnlyCollection<TenantMembershipResponse>)tenants
                .Select(t => new TenantMembershipResponse(
                    t.RefId,
                    t.Name,
                    t.Plan,
                    Names(access[t.Id], TenantAccessKind.Role),
                    Names(access[t.Id], TenantAccessKind.Permission)))
                .ToList();
        });
    }

    private static string[] Names(IEnumerable<TenantAccessGrant> grants, TenantAccessKind kind) =>
        grants.Where(g => g.Kind == kind).Select(g => g.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // ----- Tenant lifecycle --------------------------------------------------------------------

    public async Task<Result<TenantResponse>> CreateTenantAsync(int callerId, CreateTenantRequest request, CancellationToken cancellationToken = default)
    {
        // No permission gate, and none is possible: permissions are held within a tenant, so
        // requiring one to create the first tenant would be circular. Authentication is the bar.
        return await GuardAsync("CreateTenant", async () =>
        {
            var refId = await _tenants.CreateTenantAsync(request.Name, request.Description, callerId, DefaultWorkspaceName, _workspaceCreated.For(DefaultWorkspaceName), cancellationToken);
            _logger.LogInformation("Tenant '{TenantName}' created by user ID {CallerId} with RefId {RefId}", request.Name, callerId, refId);
            return new TenantResponse(refId, request.Name);
        });
    }

    public async Task<Result> UpdateTenantAsync(int tenantId, UpdateTenantRequest request, CancellationToken cancellationToken = default)
    {
        return await GuardAsync("UpdateTenant", () => _tenants.UpdateTenantAsync(tenantId, request.Name, request.Description, cancellationToken));
    }

    public async Task<Result> RemoveTenantMemberAsync(int callerId, int tenantId, Guid userRef, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveUserAsync(tenantId, userRef, cancellationToken);
        if (resolved.IsFailure)
        {
            return Result.Failure(resolved.Error);
        }

        // Workspaces owned by the removed member transfer to the caller, so removing yourself has no
        // defined recipient. Leaving a tenant is a different operation with different semantics and
        // is deliberately not this endpoint.
        if (resolved.Value.EntityId == callerId)
        {
            return Result.Failure(Error.Validation("CANNOT_REMOVE_SELF", "You cannot remove yourself from a tenant."));
        }

        return await GuardAsync("RemoveTenantMember", async () =>
        {
            await _tenants.RemoveTenantMemberAsync(resolved.Value.TenantId, resolved.Value.EntityId, callerId, cancellationToken);
            _announcer.AccessChanged(AccessChange.ForUsers(userRef));
            await _announcer.ToTenantAsync(new MemberRemovedEvent(userRef), resolved.Value.TenantId, cancellationToken);
        });
    }

    public async Task<Result> LeaveTenantAsync(int callerId, Guid callerRef, Guid tenantRef, CancellationToken cancellationToken = default)
    {
        int tenantId;
        try
        {
            tenantId = await _tenants.LeaveTenantAsync(tenantRef, callerId, cancellationToken);
        }
        catch (SqlException ex) when (LeaveRefusal(ex) is { } refusal)
        {
            _logger.LogInformation("User ID {UserId} could not leave tenant {TenantRef}: {Message}", callerId, tenantRef, ex.Message);
            return Result.Failure(refusal);
        }

        _logger.LogInformation("User ID {UserId} left tenant ID {TenantId}", callerId, tenantId);
        _announcer.AccessChanged(AccessChange.ForUsers(callerRef));
        await _announcer.ToTenantAsync(new MemberLeftEvent(callerRef), tenantId, cancellationToken);
        return Result.Success();
    }

    private static Error? LeaveRefusal(SqlException ex) => ex.Number switch
    {
        // Reads like the tenant filter's answer, so leaving cannot probe for tenants.
        50023 => Error.Forbidden("TENANT_NOT_FOUND", "Tenant not found."),
        50024 => Error.Conflict("TENANT_LEAVE_LAST", ex.Message),
        50025 => Error.Conflict("TENANT_LEAVE_SOLE_MEMBER", ex.Message),
        50026 => Error.Conflict("TENANT_SOLE_ADMINISTRATOR", ex.Message),
        _ => null
    };

    // ----- Members -----------------------------------------------------------------------------

    public async Task<Result<IPagedList<TenantMemberResponse>>> GetMembersAsync(int tenantId, string? search, int skip, int take, CancellationToken cancellationToken = default)
    {
        return await GuardAsync("GetMembers", () => _tenants.GetTenantMembersAsync(tenantId, search, skip, take, cancellationToken));
    }

    public async Task<Result> SetMemberSuspendedAsync(int callerId, int tenantId, Guid userRef, bool isSuspended, string ipAddress, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveUserAsync(tenantId, userRef, cancellationToken);
        if (resolved.IsFailure)
        {
            return Result.Failure(resolved.Error);
        }

        var userId = resolved.Value.EntityId;

        // Nobody could lift it: a suspended member holds no users.manage in the tenant.
        if (isSuspended && userId == callerId)
        {
            return Result.Failure(Error.Validation("AUTH_CANNOT_SUSPEND_SELF", "You cannot suspend yourself."));
        }

        return await GuardAsync("SetMemberSuspended", async () =>
        {
            await _tenants.SetMemberSuspendedAsync(tenantId, userId, isSuspended, cancellationToken);

            // Access is resolved per request, so the suspension takes effect on the member's next
            // call without touching their tokens - which also still work in their other tenants.
            _announcer.AccessChanged(AccessChange.ForUsers(userRef));
            await _announcer.ToTenantAsync(isSuspended ? new MemberSuspendedEvent(userRef) : new MemberUnsuspendedEvent(userRef), tenantId, cancellationToken);

            if (isSuspended)
            {
                _logger.LogInformation("Suspended user ID {UserId} in tenant ID {TenantId}", userId, tenantId);
                await _eventBus.PublishAsync(new SecurityAlertEvent(
                    "MemberSuspended",
                    $"User ID {userId} was suspended in tenant ID {tenantId} by user ID {callerId}.",
                    ipAddress,
                    $"UserId: {userId}, TenantId: {tenantId}"), cancellationToken);
            }
        });
    }

    // ----- Invitations -------------------------------------------------------------------------

    /// <summary>
    /// The role an invitation names. Accepting grants it, so naming one needs what assigning it needs,
    /// roles.manage, except for the tenant's User role, which is what an invitation naming none grants
    /// anyway, so users.manage (the endpoint's own permission) is enough for it. Without roles.manage a
    /// reference that is not the User role is refused the same whether it exists or not.
    /// </summary>
    private async Task<Result<int>> ResolveInvitedRoleAsync(int callerId, int tenantId, Guid roleRef, CancellationToken cancellationToken)
    {
        var mayGrant = await RoleGrantGuard.MayGrantRolesAsync(_accessControl, callerId, tenantId, cancellationToken);
        var roleId = await _accessControl.FindRoleIdByRefIdAsync(roleRef, tenantId, cancellationToken);
        if (!mayGrant && (roleId is null || roleId != await _accessControl.FindUserRoleIdAsync(tenantId, cancellationToken)))
        {
            return Result<int>.Failure(RoleGrantGuard.RolesManageRequired);
        }

        return roleId is { } id ? Result<int>.Success(id) : Result<int>.Failure(TenantReferences.RoleNotFound);
    }

    public async Task<Result<CreatedInvitationResponse>> CreateInvitationAsync(int callerId, int tenantId, CreateInvitationRequest request, CancellationToken cancellationToken = default)
    {
        int? roleId = null;
        if (request.RoleRef.HasValue)
        {
            var named = await ResolveInvitedRoleAsync(callerId, tenantId, request.RoleRef.Value, cancellationToken);
            if (named.IsFailure)
            {
                return Result<CreatedInvitationResponse>.Failure(named.Error);
            }

            roleId = named.Value;
        }

        // Resolved by the procedure within the tenant; one that names nothing there is WORKSPACE_NOT_FOUND.
        var workspaceRefs = (request.WorkspaceRefs ?? []).Distinct().ToList();

        var token = SecurityTokens.Generate();
        var expiresAt = _time.GetUtcNow().UtcDateTime.Add(InvitationLifetime);
        var limits = await _limits.ForTenantAsync(tenantId, cancellationToken);

        Result<CreatedInvitationResponse> result = await GuardAsync("CreateInvitation", async () =>
        {
            var created = await _tenants.CreateInvitationAsync(tenantId, request.Email, roleId, SecurityTokens.Hash(token), expiresAt, callerId, workspaceRefs, limits.Members, cancellationToken);
            _logger.LogInformation("Invitation {RefId} issued for tenant {TenantId} by user ID {CallerId}", created.RefId, tenantId, callerId);

            // Queued, not awaited: an unreachable relay must not fail an invitation that has already
            // been recorded. The administrator still gets the raw token back below and can deliver it
            // by hand, which is how every invitation worked before this host could send mail at all.
            await _mailer.QueueInvitationAsync(request.Email, created.TenantName, token, expiresAt, cancellationToken);
            await _announcer.ToTenantAsync(new InvitationSentEvent(created.RefId, request.Email, request.RoleRef, expiresAt), tenantId, cancellationToken);

            // The raw token appears here and nowhere else — not in the store, and not in this log line.
            return new CreatedInvitationResponse(created.RefId, request.Email, expiresAt.ToUtcOffset(), token);
        });
        return result.IsSuccess ? result : Result<CreatedInvitationResponse>.Failure(await _limits.WithSeatsAsync(result.Error, tenantId, cancellationToken));
    }

    public async Task<Result<IPagedList<InvitationResponse>>> GetInvitationsAsync(int tenantId, int skip, int take, CancellationToken cancellationToken = default)
    {
        return await GuardAsync("GetInvitations", () => _tenants.GetInvitationsAsync(tenantId, skip, take, cancellationToken));
    }

    public async Task<Result> RevokeInvitationAsync(int tenantId, Guid invitationRef, CancellationToken cancellationToken = default)
    {
        // Scoped by tenant in the procedure, so an invitation belonging to another tenant simply
        // matches nothing. Revoking an already-spent invitation is a no-op rather than an error:
        // the caller's intent — that this invitation cannot be redeemed — already holds.
        return await GuardAsync("RevokeInvitation", async () =>
        {
            var email = await _tenants.RevokeInvitationAsync(invitationRef, tenantId, cancellationToken);
            if (email is not null)
            {
                await _announcer.ToTenantAsync(new InvitationRevokedEvent(invitationRef, email), tenantId, cancellationToken);
            }
        });
    }

    public async Task<Result<AcceptInvitationResponse>> AcceptInvitationAsync(int callerId, Guid callerRef, string token, CancellationToken cancellationToken = default)
    {
        var tokenHash = SecurityTokens.Hash(token);

        var invitation = await _tenants.FindInvitationByTokenHashAsync(tokenHash, cancellationToken);
        if (invitation is null)
        {
            _logger.LogWarning("Invitation acceptance failed for user ID {CallerId}: no invitation matches the presented token", callerId);
            return Result<AcceptInvitationResponse>.Failure(InvalidInvitation);
        }

        // Read back for the tenant name only. The procedure re-checks validity and the address
        // match under a lock, so this is a nicety, never the gate.
        var limits = await _limits.ForTenantAsync(invitation.TenantRef, cancellationToken);
        Result<AcceptInvitationResponse> accepted = await GuardAsync("AcceptInvitation", async () =>
        {
            var tenantId = await _tenants.AcceptInvitationAsync(tokenHash, callerId, limits.Members, cancellationToken);
            _logger.LogInformation("User ID {CallerId} joined tenant {TenantRef} by invitation", callerId, invitation.TenantRef);

            _announcer.AccessChanged(AccessChange.ForUsers(callerRef));
            await _announcer.ToTenantAsync(new InvitationAcceptedEvent(invitation.RefId, invitation.Email, callerId, callerRef), tenantId, cancellationToken);
            var workspaces = await _tenants.GetInvitationWorkspacesAsync(invitation.RefId, cancellationToken);
            return new AcceptInvitationResponse(invitation.TenantRef, invitation.TenantName, workspaces);
        });
        return accepted.IsSuccess ? accepted : Result<AcceptInvitationResponse>.Failure(await _limits.WithSeatsAsync(accepted.Error, invitation.TenantRef, cancellationToken));
    }

    public async Task<Result<InvitationPreviewResponse>> PreviewInvitationAsync(string token, CancellationToken cancellationToken = default)
    {
        var invitation = await _tenants.FindInvitationPreviewByTokenHashAsync(SecurityTokens.Hash(token), cancellationToken);
        if (invitation is null)
        {
            _logger.LogInformation("Invitation preview refused: no invitation matches the presented token");
            return Result<InvitationPreviewResponse>.Failure(InvalidInvitation);
        }

        var workspaces = await _tenants.GetInvitationWorkspacesAsync(invitation.RefId, cancellationToken);
        return Result<InvitationPreviewResponse>.Success(new InvitationPreviewResponse(
            invitation.TenantName,
            invitation.InvitedBy,
            MaskEmail(invitation.Email),
            workspaces,
            StateOf(invitation),
            invitation.ExpiresAt.ToUtcOffset()));
    }

    // Accepted and revoked are final whatever the expiry says; a pending one lapses at ExpiresAt.
    private InvitationState StateOf(InvitationPreviewRow invitation) =>
        invitation.AcceptedAt is not null ? InvitationState.Accepted
        : invitation.RevokedAt is not null ? InvitationState.Revoked
        : invitation.ExpiresAt <= _time.GetUtcNow().UtcDateTime ? InvitationState.Expired
        : InvitationState.Pending;

    // Enough to recognise the address it went to, not enough to hand it on with a forwarded link: a***@example.com.
    private static string MaskEmail(string email)
    {
        int at = email.IndexOf('@');
        return at <= 0 ? "***" : $"{email[0]}***{email[at..]}";
    }

    // ----- Shared plumbing ---------------------------------------------------------------------

    private Task<Result<ResolvedEntity>> ResolveUserAsync(int tenantId, Guid userRef, CancellationToken cancellationToken) =>
        TenantReferences.ResolveMemberAsync(_tenants, tenantId, userRef, cancellationToken);

    // Only the database's guards become results (see SqlGuardErrors); a fault propagates to
    // GlobalExceptionMiddleware.
    private Task<Result> GuardAsync(string operation, Func<Task> action, Error? conflictError = null) =>
        SqlGuardErrors.GuardAsync(_logger, operation, action, conflictError);

    private Task<Result<T>> GuardAsync<T>(string operation, Func<Task<T>> action, Error? conflictError = null) =>
        SqlGuardErrors.GuardAsync<T>(_logger, operation, action, conflictError);
}
