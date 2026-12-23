using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wbskt.Management.Host.Extensions;
using Wbskt.Management.Host.Services;
using Wbskt.Management.Host.Controllers;
using Wbskt.Management.Host.Handlers;
using Wbskt.Management.Host.Handlers.Events;
using Wbskt.Management.Host.Hosting;

namespace Wbskt.Host.Tests.ManagementHost;

public sealed class HostRoleTests
{
    private static IConfiguration Config(string? role) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(role is null ? [] : [new KeyValuePair<string, string?>(HostRoles.ConfigurationKey, role)])
            .Build();

    [Theory]
    [InlineData(null, HostRole.All)]
    [InlineData("", HostRole.All)]
    [InlineData("All", HostRole.All)]
    [InlineData("ClientAuth", HostRole.ClientAuth)]
    [InlineData(" clientauth ", HostRole.ClientAuth)]
    [InlineData("Devices", HostRole.ClientAuth)]
    public void The_role_comes_from_configuration_and_defaults_to_everything(string? value, HostRole expected)
    {
        HostRoles.FromConfiguration(Config(value)).Should().Be(expected);
    }

    [Theory]
    [InlineData("Client")]
    [InlineData("1")]
    [InlineData("console")]
    public void An_unknown_role_fails_startup_instead_of_serving_everything(string value)
    {
        var act = () => HostRoles.FromConfiguration(Config(value));

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{value}*");
    }

    [Fact]
    public void A_client_auth_instance_serves_only_client_registration_and_login()
    {
        var controllers = typeof(ClientsController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        controllers.Where(t => HostRole.ClientAuth.Serves(t))
            .Should().BeEquivalentTo([typeof(ClientAuthController), typeof(ClientRegistrationsController)]);
        controllers.Should().OnlyContain(t => HostRole.All.Serves(t));
    }

    /// <summary>
    /// #781: event log retention is a periodic job, so a client-auth instance, which runs none of them,
    /// does not run it either.
    /// </summary>
    [Theory]
    [InlineData(HostRole.All, true)]
    [InlineData(HostRole.ClientAuth, false)]
    public void Event_log_retention_runs_only_on_a_full_instance(HostRole role, bool runs)
    {
        var services = new ServiceCollection();

        services.AddDatabaseEventLogging(Config(null), role);

        services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(EventLogRetentionService))
            .Should().Be(runs);
    }

    /// <summary>
    /// #1141: a client-auth instance publishes but consumes nothing, so it never competes with a full
    /// instance for a shared queue (#1138 lost message counts that way).
    /// </summary>
    [Fact]
    public void Only_a_full_instance_consumes_from_the_bus()
    {
        ConsumerTypes(HostRole.ClientAuth).Should().BeEmpty();
        ConsumerTypes(HostRole.All).Should().Contain([typeof(ClientMessageTypeRecorder), typeof(ClientPresenceHandler), typeof(EventLoggerHandler)]);
    }

    private static IReadOnlyCollection<Type> ConsumerTypes(HostRole role)
    {
        var services = new ServiceCollection();
        services.AddManagementEventBus(Config(null), role);
        return services
            .Select(d => d.ServiceType)
            .Where(t => t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MassTransit.IConsumer<>)))
            .ToList();
    }

    /// <summary>
    /// Everything a client-auth instance serves is reached before a user has signed in, so none of it
    /// may need a user token. A controller added to the set that does would fail on every call.
    /// </summary>
    [Fact]
    public void Every_controller_a_clients_instance_serves_is_anonymous()
    {
        HostRoles.ClientAuthControllers.Should().OnlyContain(t =>
            t.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true).Length > 0);
    }
}
