using Wbskt.EventBus.RabbitMQ;
using Wbskt.Management.Host.Handlers.Events;
using Wbskt.Management.Host.Hosting;

namespace Wbskt.Management.Host.Extensions;

public static class ManagementEventBusExtensions
{
    /// <summary>
    /// The bus, with the host's consumers on a full instance only. A <see cref="HostRole.ClientAuth"/>
    /// instance publishes but consumes nothing: consuming, it would compete with the full instances for
    /// every shared queue, so a handler that assumes one batch at a time per queue, or a client's events
    /// in order, would run on two hosts at once (#1138, #1141), and bus work would share the process
    /// that is split off to keep client sign-in apart.
    /// </summary>
    public static void AddManagementEventBus(this IServiceCollection services, IConfiguration configuration, HostRole role)
    {
        var eventLogging = services.AddDatabaseEventLogging(configuration, role);
        bool consumes = role == HostRole.All;

        services.AddRabbitMqEventBus(configuration,
            configureBus: configurator =>
            {
                if (consumes)
                {
                    eventLogging(configurator);
                    configurator.AddAutoSignalRForwarding();
                }
            },
            // The audit log retries whole batches on a longer schedule of its own.
            endpointsWithOwnRetry: [EventLoggerHandlerDefinition.QueueName],
            consumerAssemblies: consumes ? [typeof(Program).Assembly] : []);
    }
}
