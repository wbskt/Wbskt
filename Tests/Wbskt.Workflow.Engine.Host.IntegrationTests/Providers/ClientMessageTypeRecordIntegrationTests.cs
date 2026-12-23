using System.Data;
using Microsoft.Data.SqlClient;
using Wbskt.Management.Host.Models;
using Wbskt.Management.Host.Providers;
using Wbskt.Workflow.Engine.Host.IntegrationTests.Infrastructure;

namespace Wbskt.Workflow.Engine.Host.IntegrationTests.Providers;

/// <summary>ClientMessageTypes_Record counts every message, and dates a new type from its earliest.</summary>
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
            Task first = RecordAsync(provider, start, new ClientMessageTypeTally(clientId, "live.reading", 32, earlier.AddSeconds(-2), earlier, "31"));
            Task second = RecordAsync(provider, start, new ClientMessageTypeTally(clientId, "live.reading", 34, earlier, later, "65"));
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

    [SkippableFact]
    public async Task A_new_type_is_first_seen_at_its_earliest_message()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        var provider = new ClientMessageTypeProvider(ProviderFactory.BuildConfiguration(fixture.ConnectionString));
        int clientId = await CreateClientAsync(Random.Shared.Next(1_000_000, int.MaxValue));
        var first = new DateTime(2026, 12, 23, 10, 38, 54, 651, DateTimeKind.Utc);
        var last = first.AddSeconds(2);

        await provider.RecordAsync([new ClientMessageTypeTally(clientId, "live.reading", 66, first, last, "65")], 100);
        await provider.RecordAsync([new ClientMessageTypeTally(clientId, "live.reading", 16, last.AddSeconds(1), last.AddSeconds(2), "81")], 100);

        var recorded = Assert.Single(await provider.GetByClientAsync(clientId));
        Assert.Equal(first, recorded.FirstSeenAt);
        Assert.Equal(last.AddSeconds(2), recorded.LastSeenAt);
        Assert.Equal(82, recorded.Count);
    }

    // The previous image sends @Rows without first-seen times until it is replaced (#1142).
    [SkippableFact]
    public async Task A_batch_from_the_previous_image_still_counts()
    {
        Skip.IfNot(fixture.IsAvailable, Skipped);
        int clientId = await CreateClientAsync(Random.Shared.Next(1_000_000, int.MaxValue));
        var seen = new DateTime(2026, 12, 23, 10, 38, 56, 528, DateTimeKind.Utc);
        using var rows = new DataTable();
        rows.Columns.Add("ClientId", typeof(int));
        rows.Columns.Add("Type", typeof(string));
        rows.Columns.Add("MessageCount", typeof(int));
        rows.Columns.Add("LastSeenAt", typeof(DateTime));
        rows.Columns.Add("SamplePayload", typeof(string));
        rows.Rows.Add(clientId, "live.reading", 5, seen, "4");

        await using (var conn = new SqlConnection(fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand("dbo.ClientMessageTypes_Record", conn) { CommandType = CommandType.StoredProcedure };
            var parameter = cmd.Parameters.AddWithValue("@Rows", rows);
            parameter.SqlDbType = SqlDbType.Structured;
            parameter.TypeName = "dbo.ClientMessageTypeTableType";
            cmd.Parameters.AddWithValue("@MaxPerClient", 100);
            await cmd.ExecuteNonQueryAsync();
        }

        var provider = new ClientMessageTypeProvider(ProviderFactory.BuildConfiguration(fixture.ConnectionString));
        var recorded = Assert.Single(await provider.GetByClientAsync(clientId));
        Assert.Equal(5, recorded.Count);
        Assert.Equal(seen, recorded.FirstSeenAt);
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
