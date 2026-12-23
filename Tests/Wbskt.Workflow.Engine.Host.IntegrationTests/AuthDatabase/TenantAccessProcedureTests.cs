using System.Data;
using Microsoft.Data.SqlClient;
using Wbskt.Workflow.Engine.Host.IntegrationTests.Infrastructure;

namespace Wbskt.Workflow.Engine.Host.IntegrationTests.AuthDatabase;

/// <summary>
/// <c>dbo.TenantAccess_GetBy_UserId</c>, behind the plan, roles and permissions on <c>GET /api/v1/tenants</c>
/// (#1134): only what the user holds tenant-wide, roles through groups included, and nothing where they
/// are suspended.
/// </summary>
[Collection("SqlEdge")]
public sealed class TenantAccessProcedureTests(AuthSqlFixture fixture)
{
    private const string Skipped = "SQL Server not reachable — skipping.";

    [SkippableFact]
    public async Task The_owner_holds_the_Admin_role_and_every_permission_tenant_wide()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        int ownerId = await CreateUserAsync();
        int tenantId = await CreateTenantForAsync(ownerId);

        var access = await GetAccessAsync(ownerId);

        Assert.Equal(["Admin"], Names(access, tenantId, "Role"));
        Assert.Equal(await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Permissions"), Names(access, tenantId, "Permission").Count);
        Assert.Equal("Free", await ScalarAsync<string>("SELECT PlanCode FROM dbo.Tenants WHERE Id = @p0", tenantId));
    }

    [SkippableFact]
    public async Task A_workspace_scoped_role_is_not_listed_but_a_group_role_is()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        int ownerId = await CreateUserAsync();
        int tenantId = await CreateTenantForAsync(ownerId);
        int workspaceId = await ScalarAsync<int>("SELECT TOP (1) Id FROM dbo.Workspaces WHERE TenantId = @p0", tenantId);
        int userRoleId = await ScalarAsync<int>("SELECT Id FROM dbo.Roles WHERE TenantId = @p0 AND Kind = N'User'", tenantId);
        int adminRoleId = await ScalarAsync<int>("SELECT Id FROM dbo.Roles WHERE TenantId = @p0 AND Kind = N'Admin'", tenantId);

        int memberId = await CreateUserAsync();
        await ExecSqlAsync("INSERT INTO dbo.TenantMembers (TenantId, UserId) VALUES (@p0, @p1);", tenantId, memberId);
        await ExecSqlAsync("INSERT INTO dbo.UserRoles (UserId, RoleId, TenantId, WorkspaceId) VALUES (@p0, @p1, @p2, @p3);", memberId, adminRoleId, tenantId, workspaceId);

        Assert.Empty(Names(await GetAccessAsync(memberId), tenantId, "Role"));
        Assert.Empty(Names(await GetAccessAsync(memberId), tenantId, "Permission"));

        int groupId = await ScalarAsync<int>("INSERT INTO dbo.Groups (TenantId, Name) OUTPUT INSERTED.Id VALUES (@p0, N'Field techs');", tenantId);
        await ExecSqlAsync("INSERT INTO dbo.UserGroups (UserId, GroupId) VALUES (@p0, @p1);", memberId, groupId);
        await ExecSqlAsync("INSERT INTO dbo.GroupRoles (GroupId, RoleId, TenantId, WorkspaceId) VALUES (@p0, @p1, @p2, NULL);", groupId, userRoleId, tenantId);

        var access = await GetAccessAsync(memberId);
        Assert.Equal(["User"], Names(access, tenantId, "Role"));
        Assert.NotEmpty(Names(access, tenantId, "Permission"));
    }

    [SkippableFact]
    public async Task A_suspended_member_holds_nothing_in_that_tenant()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        int ownerId = await CreateUserAsync();
        int tenantId = await CreateTenantForAsync(ownerId);
        int memberId = await CreateUserAsync();
        int adminRoleId = await ScalarAsync<int>("SELECT Id FROM dbo.Roles WHERE TenantId = @p0 AND Kind = N'Admin'", tenantId);
        await ExecSqlAsync("INSERT INTO dbo.TenantMembers (TenantId, UserId, IsSuspended) VALUES (@p0, @p1, 1);", tenantId, memberId);
        await ExecSqlAsync("INSERT INTO dbo.UserRoles (UserId, RoleId, TenantId, WorkspaceId) VALUES (@p0, @p1, @p2, NULL);", memberId, adminRoleId, tenantId);

        Assert.DoesNotContain(await GetAccessAsync(memberId), a => a.TenantId == tenantId);
    }

    private static List<string> Names(IEnumerable<(int TenantId, string Kind, string Name)> access, int tenantId, string kind) =>
        access.Where(a => a.TenantId == tenantId && a.Kind == kind).Select(a => a.Name).ToList();

    private async Task<List<(int TenantId, string Kind, string Name)>> GetAccessAsync(int userId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new SqlCommand("dbo.TenantAccess_GetBy_UserId", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@UserId", userId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(int, string, string)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    private async Task<int> CreateTenantForAsync(int ownerId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new SqlCommand("dbo.Tenant_Create", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@Name", "access-test");
        cmd.Parameters.AddWithValue("@Description", "access-test");
        cmd.Parameters.AddWithValue("@OwnerUserId", ownerId);
        cmd.Parameters.AddWithValue("@WorkspaceName", "Default Workspace");
        cmd.Parameters.Add("@RefId", SqlDbType.UniqueIdentifier).Direction = ParameterDirection.Output;
        cmd.Parameters.Add("@TenantId", SqlDbType.Int).Direction = ParameterDirection.Output;
        await cmd.ExecuteNonQueryAsync();
        return (int)cmd.Parameters["@TenantId"].Value;
    }

    private async Task<int> CreateUserAsync()
    {
        string unique = $"access-{Guid.NewGuid():N}";
        return await ScalarAsync<int>(
            "INSERT INTO dbo.Users (Username, Email, PasswordHash, IsActive) OUTPUT INSERTED.Id VALUES (@p0, @p1, 'hash', 1);",
            unique, $"{unique}@example.test");
    }

    private async Task ExecSqlAsync(string sql, params object[] args)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        for (int i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue($"@p{i}", args[i]);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        for (int i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue($"@p{i}", args[i]);
        }

        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var conn = new SqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }
}
