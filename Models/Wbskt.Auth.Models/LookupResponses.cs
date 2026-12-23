using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Wbskt.Models.Billing;

namespace Wbskt.Auth.Models;

// Responses expose RefId only. The internal integer Id is a database concern and must not cross
// the API boundary (see "The ID Boundary" in Docs/Coding.Conventions.md).
public record PermissionResponse(string Slug, string? Description);

public record RoleResponse(Guid RefId, string Name, string? Description);

public record GroupResponse(Guid RefId, string Name, Guid? ParentGroupRefId);

public record TenantResponse(Guid RefId, string Name);

/// <summary>
/// A tenant the caller belongs to, as <c>GET /api/v1/tenants</c> lists it: enough to draw it and decide
/// what the caller may do there without a call per tenant.
/// </summary>
/// <param name="RefId">The tenant's reference, which every other tenant route takes.</param>
/// <param name="Name">The tenant's name.</param>
/// <param name="Plan">The tenant's plan.</param>
/// <param name="Roles">The names of the roles the caller holds tenant-wide, directly or through a group, sorted by name; empty when they hold only workspace roles.</param>
/// <param name="Permissions">The permissions the caller holds tenant-wide, the set the tenant's own routes check, sorted.</param>
public record TenantMembershipResponse(Guid RefId, string Name, PlanCode Plan, IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> Permissions);

public record CreateRoleRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name,

    [StringLength(255)]
    string? Description);

public record UpdateRoleRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name,

    [StringLength(255)]
    string? Description);

public record CreateGroupRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name,

    Guid? ParentGroupRef);

public record UpdateGroupRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name);

/// <summary>
/// Scope for an assignment. A null <c>WorkspaceRef</c> means tenant-wide, which applies in every
/// workspace of the tenant.
/// </summary>
public record AssignmentScopeRequest(Guid? WorkspaceRef);

/// <summary>
/// Grants or denies a permission directly to a user, at a scope. A null <c>WorkspaceRef</c> means
/// tenant-wide.
/// </summary>
public record GrantPermissionRequest(
    [Required]
    [StringLength(100)]
    string Slug,

    bool IsDeny = false,

    Guid? WorkspaceRef = null);

/// <summary>
/// Grants or denies a permission on a role. Deliberately has no workspace scope: a role permission
/// is part of the role definition, and the scope is chosen when the role is assigned. Sharing
/// <see cref="GrantPermissionRequest"/> here would accept a <c>WorkspaceRef</c> that could only be
/// ignored, so the caller would get a success response for a scope that was never applied.
/// <para>
/// Unmapped members are rejected rather than dropped. Removing the property alone is not enough —
/// the default is to ignore what it cannot bind, which is the same silent success by another route.
/// This turns a caller who still sends <c>workspaceRef</c> into a 400 that names the mistake.
/// </para>
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record GrantRolePermissionRequest(
    [Required]
    [StringLength(100)]
    string Slug,

    bool IsDeny = false);

/// <summary>A member's fields to change in one tenant; a field left null stays as it is.</summary>
public record UpdateMemberRequest(bool? IsSuspended);

public record CreateTenantRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name,

    [StringLength(500)]
    string? Description);

public record UpdateTenantRequest(
    [Required]
    [StringLength(100, MinimumLength = 1)]
    string Name,

    [StringLength(500)]
    string? Description);

/// <summary>
/// Invites an address to a tenant. A null <c>RoleRef</c> creates a member with no role, which an
/// administrator then assigns — the same end state as inviting and assigning separately.
/// </summary>
public record CreateInvitationRequest(
    [Required]
    [EmailAddress]
    [StringLength(100)]
    string Email,

    Guid? RoleRef = null,

    // Workspaces of this tenant the invitee joins when they accept. Optional.
    [MaxLength(50)]
    IReadOnlyList<Guid>? WorkspaceRefs = null);

/// <summary>
/// A pending invitation as listed by an administrator. Deliberately carries no token: the raw value
/// is returned once, by the call that issued it, and is not recoverable afterwards.
/// </summary>
public record InvitationResponse(Guid RefId, string Email, Guid? RoleRef, string? RoleName, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt, IReadOnlyList<Guid> WorkspaceRefs);

/// <summary>
/// The result of issuing an invitation. <c>Token</c> is the only time the raw token exists outside
/// the invitee's hands — only its hash is stored.
/// <para>
/// It is returned to the caller rather than emailed because this codebase has no mail transport
/// (TODO(arch): deliver the invitation directly once one exists). Until then the administrator sends
/// the link, which is the "copy invite link" behaviour of most consoles anyway.
/// </para>
/// </summary>
public record CreatedInvitationResponse(Guid RefId, string Email, DateTimeOffset ExpiresAt, string Token);

/// <summary>
/// What <c>TenantInvitation_Create</c> hands back: the new invitation's reference and the display
/// name of the tenant it belongs to, which the invitation mail needs in order to say what the
/// recipient is being invited to.
/// </summary>
public record CreatedInvitation(Guid RefId, string TenantName);

public record AcceptInvitationRequest(
    [Required]
    [StringLength(255)]
    string Token);

/// <summary>
/// Identifies the tenant just joined, and the workspaces the invitation added the caller to (none when it
/// named none), so a client can open the right one straight away.
/// </summary>
public record AcceptInvitationResponse(Guid TenantRef, string TenantName, IReadOnlyCollection<InvitationWorkspace> Workspaces);

/// <summary>An invitation's token, to read what it invites to before signing in.</summary>
public record InvitationPreviewRequest(
    [Required]
    [StringLength(255)]
    string Token);

/// <summary>
/// What an invitation invites to, for the invite page before sign-in: the account, who sent it, the address it
/// was sent to (masked, since a forwarded link should not hand the address on), the workspaces it joins, and
/// its state. <c>ExpiresAt</c> is when a pending one stops working.
/// </summary>
public record InvitationPreviewResponse(
    string AccountName,
    string? InvitedBy,
    string Email,
    IReadOnlyCollection<InvitationWorkspace> Workspaces,
    InvitationState State,
    DateTimeOffset ExpiresAt);

/// <summary>A workspace an invitation joins its invitee to.</summary>
public record InvitationWorkspace(Guid RefId, string Name);

/// <summary>Whether an invitation can still be accepted (<c>Pending</c>), and if not, why.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvitationState>))]
public enum InvitationState
{
    Pending,
    Expired,
    Accepted,
    Revoked
}

/// <summary>
/// A user as seen by tenant administration. <paramref name="IsActive"/> is the account, across every
/// tenant; <paramref name="IsSuspended"/> is this tenant only. <paramref name="IsOwner"/> is set only
/// in a workspace's member list, where it marks the workspace's owner, whom removing refuses
/// (<c>WORKSPACE_OWNER_PROTECTED</c>); a tenant's member list leaves it out.
/// </summary>
public record TenantMemberResponse(
    Guid RefId,
    string Username,
    string Email,
    bool IsActive,
    bool IsSuspended,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsOwner = null);

/// <summary>A role held by a user or group, with the scope it was granted at.</summary>
public record RoleAssignmentResponse(Guid RoleRef, string RoleName, Guid? WorkspaceRef);

/// <summary>A permission granted directly to a user, with its scope and whether it is a denial.</summary>
public record UserPermissionAssignmentResponse(string Slug, bool IsDeny, Guid? WorkspaceRef);

/// <summary>A permission attached to a role definition. Role permissions are unscoped.</summary>
public record RolePermissionAssignmentResponse(string Slug, bool IsDeny);

public record GroupMembershipResponse(Guid GroupRef, string GroupName);
