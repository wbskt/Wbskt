using Microsoft.Data.SqlClient;
using Wbskt.Management.Host.Models;
using Wbskt.Management.Host.Providers;
using Wbskt.Workflow.Engine.Host.IntegrationTests.Infrastructure;

namespace Wbskt.Workflow.Engine.Host.IntegrationTests.Providers;

/// <summary>ClientMessageTypes_Record keeps every message of two batches that record a client's new type at once.</summary>
[Collection("SqlEdge")]
public sealed class ClientMessageTypeRecordIntegrationTests(SqlEdgeFixture fixture)
{
    private const string Skipped = "SQL Server is not reachable.";
    private const int Rounds = 25;

    [SkippableFact]
    public async Task Two_batches_recording_a_new_type_at_once_both_count()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        var provider = new ClientMessageTypeProvider(ProviderFactory.BuildConfiguration(fixture.ConnectionString));
        int workspaceId = Random.Shared.Next(1_000_000, int.MaxValue);
        var earlier = DateTime.UtcNow.AddSeconds(-2);
        var later = DateTime.UtcNow;

        // One round rarely lines the two batches up, so race several fresh clients.
        var lost = new List<int>();
        for (int round = 0; round < Rounds; round++)
        {
            int clientId = await CreateClientAsync(workspaceId);
            using var start = new SemaphoreSlim(0, 2);
            Task first = RecordAsync(provider, start, new ClientMessageTypeTally(clientId, "live.reading", 32, earlier, "31"));
            Task second = RecordAsync(provider, start, new ClientMessageTypeTally(clientId, "live.reading", 34, later, "65"));
            start.Release(2);
            await Task.WhenAll(first, second);

            var recorded = Assert.Single(await provider.GetByClientAsync(clientId));
            if (recorded.Count != 66)
            {
                lost.Add(round);
            }
        }

        Assert.Empty(lost);
    }

    private static async Task RecordAsync(ClientMessageTypeProvider provider, SemaphoreSlim start, ClientMessageTypeTally tally)
    {
        await start.WaitAsync();
        await provider.RecordAsync([tally], 100);
    }

    private async Task<int> CreateClientAsync(int workspaceId)
    {
        await using var conn = new SqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("""
            DECLARE @PolicyId INT;
            INSERT INTO dbo.RegistrationPolicies (WorkspaceId, Pin, Name) VALUES (@WorkspaceId, LEFT(REPLACE(CONVERT(NVARCHAR(36), NEWID()), '-', ''), 20), N'types');
            SET @PolicyId = SCOPE_IDENTITY();
            INSERT INTO dbo.Clients (WorkspaceId, PolicyId, Name, SecretHash) OUTPUT INSERTED.Id
            VALUES (@WorkspaceId, @PolicyId, N'types', 0x00);
            """, conn);
        cmd.Parameters.AddWithValue("@WorkspaceId", workspaceId);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
}
