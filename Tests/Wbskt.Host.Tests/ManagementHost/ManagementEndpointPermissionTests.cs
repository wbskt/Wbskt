using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Wbskt.Infrastructure;
using Wbskt.Infrastructure.Authorization;
using Wbskt.Management.Host.Authorization;
using Wbskt.Primitives.Constants;

namespace Wbskt.Host.Tests.ManagementHost;

/// <summary>
/// Permissions on the management host are declared with <see cref="RequiresPermissionAttribute"/>
/// rather than checked by hand, so they can be read, and pinned, from metadata. A workspace-scoped
/// action without one fails here instead of shipping open to any member of the workspace.
/// </summary>
public sealed class ManagementEndpointPermissionTests
{
    // Contained, not a prefix: routes start with the API version (api/v1/workspaces/...), and a prefix
    // check written before it matched nothing, so it passed whatever it was given.
    private const string WorkspaceRouteSegment = "/workspaces/{workspaceRef";

    /// <summary>What every workspace-scoped action requires. A change here is a change to who can do what.</summary>
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["ClientReadingsController.Get"] = PermissionNames.ClientsRead,
        ["ClientReadingsController.GetCsv"] = PermissionNames.ClientsRead,
        ["ClientsController.GetAll"] = PermissionNames.ClientsRead,
        ["ClientsController.GetCounts"] = PermissionNames.ClientsRead,
        ["ClientsController.GetTags"] = PermissionNames.ClientsRead,
        ["ClientsController.GetDetail"] = PermissionNames.ClientsRead,
        ["ClientsController.Update"] = PermissionNames.ClientsUpdate,
        ["ClientsController.UpdateStatuses"] = PermissionNames.ClientsUpdate,
        ["ClientsController.Delete"] = PermissionNames.ClientsManage,
        ["ClientsController.RotateSecret"] = PermissionNames.ClientsManage,
        ["ClientsController.GetState"] = PermissionNames.ClientsRead,
        ["ClientsController.SetTags"] = PermissionNames.ClientsUpdate,
        ["ClientsController.GetMessageTypes"] = PermissionNames.ClientsRead,
        ["ClientsController.SendCommand"] = PermissionNames.ClientsCommand,
        ["ClientsController.SendOta"] = PermissionNames.ClientsFirmware,
        ["ClientsController.GetCommands"] = PermissionNames.ClientsRead,
        ["ClientsController.CancelCommand"] = PermissionNames.ClientsCommand,
        ["ClientsController.GetComms"] = PermissionNames.LogsRead,
        ["ClientsController.Ping"] = PermissionNames.ClientsPing,
        ["EventLogsController.GetLogs"] = PermissionNames.LogsRead,
        ["EventLogsController.GetSummary"] = PermissionNames.LogsRead,
        ["EventLogsController.GetCsv"] = PermissionNames.LogsRead,
        ["WorkspaceCreditCapController.Put"] = PermissionNames.BillingManage,
        ["WorkspaceUsageController.Get"] = PermissionNames.BillingRead,
        ["WorkspaceUsageController.ListTopUps"] = PermissionNames.BillingRead,
        ["IntegrationsController.GetAll"] = PermissionNames.IntegrationsRead,
        ["IntegrationsController.Get"] = PermissionNames.IntegrationsRead,
        ["IntegrationsController.GetUsage"] = PermissionNames.IntegrationsRead,
        ["IntegrationsController.GetChats"] = PermissionNames.IntegrationsRead,
        ["IntegrationsController.Create"] = PermissionNames.IntegrationsManage,
        ["IntegrationsController.Update"] = PermissionNames.IntegrationsManage,
        ["IntegrationsController.Delete"] = PermissionNames.IntegrationsManage,
        ["IntegrationsController.Test"] = PermissionNames.IntegrationsManage,
        ["MessageTemplatesController.GetAll"] = PermissionNames.TemplatesRead,
        ["MessageTemplatesController.Create"] = PermissionNames.TemplatesManage,
        ["MessageTemplatesController.Update"] = PermissionNames.TemplatesManage,
        ["MessageTemplatesController.Delete"] = PermissionNames.TemplatesManage,
        ["RegistrationPoliciesController.GetAll"] = PermissionNames.PoliciesRead,
        ["RegistrationPoliciesController.Get"] = PermissionNames.PoliciesRead,
        ["RegistrationPoliciesController.Create"] = PermissionNames.PoliciesManage,
        ["RegistrationPoliciesController.Update"] = PermissionNames.PoliciesManage,
        ["RegistrationPoliciesController.RotatePin"] = PermissionNames.PoliciesManage,
        ["RegistrationPoliciesController.Delete"] = PermissionNames.PoliciesManage,
        ["SharedVariablesController.List"] = PermissionNames.WorkflowsRead,
        ["SharedVariablesController.Get"] = PermissionNames.WorkflowsRead,
        ["SharedVariablesController.Set"] = PermissionNames.WorkflowsExecute,
        ["WorkflowHistoryController.List"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.List"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.ListForWorkspace"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.GetWorkspaceStats"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.GetStats"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.Get"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.GetDefinition"] = PermissionNames.WorkflowsRead,
        ["WorkflowRunsController.Cancel"] = PermissionNames.WorkflowsExecute,
        ["WorkflowRunsController.Signal"] = PermissionNames.WorkflowsExecute,
        ["WorkflowDraftsController.GetAll"] = PermissionNames.WorkflowsRead,
        ["WorkflowDraftsController.Get"] = PermissionNames.WorkflowsRead,
        ["WorkflowDraftsController.Save"] = PermissionNames.WorkflowsCreate,
        ["WorkflowDraftsController.Discard"] = PermissionNames.WorkflowsCreate,
        ["WorkflowDraftsController.Publish"] = PermissionNames.WorkflowsCreate,
        ["WorkflowDraftsController.StartTestRun"] = $"All({PermissionNames.WorkflowsExecute}, {PermissionNames.WorkflowsCreate})",
        ["WorkflowsController.Publish"] = PermissionNames.WorkflowsCreate,
        ["WorkflowsController.ValidateDefinition"] = PermissionNames.WorkflowsCreate,
        ["WorkflowsController.GetAll"] = PermissionNames.WorkflowsRead,
        ["WorkflowsController.GetCurrent"] = PermissionNames.WorkflowsRead,
        ["WorkflowsController.GetVersions"] = PermissionNames.WorkflowsRead,
        ["WorkflowsController.GetVersion"] = PermissionNames.WorkflowsRead,
        ["WorkflowsController.Deprecate"] = PermissionNames.WorkflowsDelete,
        ["WorkflowsController.Enable"] = PermissionNames.WorkflowsExecute,
        ["WorkflowsController.Disable"] = PermissionNames.WorkflowsExecute,
        ["WorkflowsController.Delete"] = PermissionNames.WorkflowsDelete,
        ["WorkflowsController.Reinstate"] = PermissionNames.WorkflowsDelete,
        ["WorkflowsController.StartManualRun"] = PermissionNames.WorkflowsExecute,
        ["WorkflowTriggersController.GetRecent"] = PermissionNames.WorkflowsRead,
        ["WorkspaceMessageStatsController.Get"] = PermissionNames.ClientsRead,
        ["WorkspaceMessageStatsController.GetHistory"] = PermissionNames.ClientsRead,
        ["ClientMessageStatsController.GetHistory"] = PermissionNames.ClientsRead,
        ["WorkspaceCountsController.Get"] = $"All({PermissionNames.ClientsRead}, {PermissionNames.PoliciesRead}, {PermissionNames.WorkflowsRead})",
    };

    private static Assembly ManagementHostAssembly => typeof(global::Wbskt.Management.Host.Program).Assembly;

    [Fact]
    public void Every_workspace_scoped_action_declares_its_permissions()
    {
        var scoped = Actions()
            .Where(a => a.Route.Contains(WorkspaceRouteSegment, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var undeclared = scoped
            .Where(a => a.Requirements.Count == 0 && !a.Keyed)
            .Select(a => $"{a.Name} ({a.Route})")
            .ToList();

        scoped.Should().HaveCountGreaterThan(Expected.Count / 2, "the route filter must find the workspace-scoped actions, or this test checks nothing");
        undeclared.Should().BeEmpty("a workspace-scoped action needs [RequiresPermission], or any member of the workspace could call it");
    }

    [Fact]
    public void A_host_to_host_action_with_a_workspace_in_its_route_is_never_open_to_users()
    {
        var keyed = Actions().Where(a => a.Keyed).ToList();

        keyed.Should().OnlyContain(a => a.Route.StartsWith(InternalRoutes.Prefix + "/", StringComparison.Ordinal),
            "a keyed action is for another host, so it lives under the internal prefix Traefik never routes");
        keyed.Should().OnlyContain(a => a.Requirements.Count == 0, "a keyed action has no signed-in user whose permissions could be checked");
    }

    [Fact]
    public void Each_action_requires_exactly_the_permissions_it_always_has()
    {
        var actual = Actions()
            .Where(a => a.Requirements.Count > 0)
            .ToDictionary(a => a.Name, a => Describe(a.Requirements));

        actual.Should().BeEquivalentTo(Expected);
    }

    [Fact]
    public void Only_actions_with_requirements_bind_the_workspace_id()
    {
        var unbound = Actions()
            .Where(a => a.Requirements.Count == 0
                        && a.Method.GetParameters().Any(p => p.GetCustomAttribute<FromWorkspaceAttribute>() is not null))
            .Select(a => a.Name)
            .ToList();

        unbound.Should().BeEmpty("[FromWorkspace] is only bound once the filter has resolved the workspace");
    }

    [Fact]
    public void Every_permission_named_exists()
    {
        var known = typeof(PermissionNames).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet();

        Actions().SelectMany(a => a.Requirements).SelectMany(r => r.Permissions)
            .Should().OnlyContain(p => known.Contains(p));
    }

    private static string Describe(IReadOnlyList<RequiresPermissionAttribute> requirements)
    {
        return string.Join(" & ", requirements.Select(r =>
            r.Permissions.Count == 1 ? r.Permissions[0] : $"{r.Mode}({string.Join(", ", r.Permissions)})"));
    }

    private sealed record Action(string Name, string Route, MethodInfo Method, IReadOnlyList<RequiresPermissionAttribute> Requirements, bool Keyed);

    private static IEnumerable<Action> Actions()
    {
        var controllers = ManagementHostAssembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t));

        foreach (var controller in controllers)
        {
            var prefix = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            var methods = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<NonActionAttribute>() is null && !m.IsSpecialName);

            foreach (var method in methods)
            {
                var templates = method.GetCustomAttributes<HttpMethodAttribute>().Select(h => h.Template).DefaultIfEmpty(null);
                foreach (var template in templates)
                {
                    var route = template is null ? prefix : template.StartsWith("api/") ? template : $"{prefix}/{template}";
                    yield return new Action($"{controller.Name}.{method.Name}", route, method,
                        WorkspacePermissionFilter.RequirementsFor(method, controller),
                        HasKey<InternalApiKeyAttribute>(controller, method) || HasKey<AdminApiKeyAttribute>(controller, method));
                }
            }
        }
    }

    private static bool HasKey<TAttribute>(Type controller, MethodInfo method)
        where TAttribute : Attribute =>
        controller.GetCustomAttribute<TAttribute>() is not null || method.GetCustomAttribute<TAttribute>() is not null;
}
