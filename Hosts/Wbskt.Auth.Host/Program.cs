using Microsoft.AspNetCore.Identity;
using OpenTelemetry.Metrics;
using System.Net.Mail;
using Wbskt.Infrastructure.Billing;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using StackExchange.Redis;
using Microsoft.Extensions.Options;
using Wbskt.Auth.Host.Authorization;
using Wbskt.Auth.Host.Controllers;
using Wbskt.Auth.Host.Providers;
using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Host.Services;
using Wbskt.Auth.Host.Services.Billing;
using Wbskt.Auth.Host.Services.Email;
using Wbskt.Auth.Host.Services.Passwords;
using Wbskt.Infrastructure.Middlewares;
using Wbskt.Infrastructure.Events;
using Wbskt.Infrastructure.Events.Outbox;
using Wbskt.Auth.Host.Telemetry;
using Wbskt.EventBus.RabbitMQ;
using Wbskt.Infrastructure;
using Wbskt.Infrastructure.StaffActions;
using Wbskt.Infrastructure.Hosting;
using Wbskt.Infrastructure.Authorization;
using Wbskt.Infrastructure.Configuration;
using Wbskt.Infrastructure.Email;
using Wbskt.Infrastructure.HealthChecks;
using Wbskt.Infrastructure.Json;
using Wbskt.Infrastructure.Security;
using Wbskt.Infrastructure.Telemetry;
using Wbskt.Primitives;

namespace Wbskt.Auth.Host;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WbsktHost.CreateBuilder(typeof(Program), args, "serilog.json", "connectionstrings.json", "rabbitmq.json", "email.json");

        // Logs and events name an address by a keyed fingerprint; see EmailFingerprint.
        EmailFingerprint.UseKeyFrom(builder.Configuration);

        // Add services to the container.
        builder.Services.AddSingleton<AuthMetrics>();
        builder.Services.AddSingleton<IWorkerTickMetrics>(sp => sp.GetRequiredService<AuthMetrics>());
        builder.Services.AddSingleton<IIdentityService, IdentityService>();
        // Signs user tokens and is the only host that can; validates them with its own keys.
        builder.Services.AddWbsktTokenIssuer(JwtIssuers.Auth);
        builder.Services.AddWbsktJwtTrust(JwtIssuers.Auth, JwtAudiences.Api);
        builder.Services.AddAccessTokenRevocation(builder.Configuration);
        builder.Services.AddScoped<IAccountProvider, AccountProvider>();
        builder.Services.AddScoped<ISessionProvider, SessionProvider>();
        builder.Services.AddScoped<ITenantProvider, TenantProvider>();
        builder.Services.AddScoped<IAccessControlProvider, AccessControlProvider>();
        builder.Services.AddUserIdLookup(sp => new AuthUserIdLookup(sp.GetRequiredService<IAccountProvider>()));
        // Sign-in, passwords and registration publish through the queued bus, so none of them waits
        // on RabbitMQ; see QueuedEventBus. So does tenant administration, below.
        builder.Services.AddQueuedEventBus();
        builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        builder.Services.AddSingleton(sp => new PasswordHashing(
            sp.GetRequiredService<IPasswordHasher<User>>(),
            sp.GetRequiredService<AuthMetrics>(),
            builder.Configuration.GetValue("Auth:PasswordHashing:Concurrency", PasswordHashing.DefaultConcurrency)));
        builder.Services.AddSingleton<SessionTokens>();
        builder.Services.AddScopedWithQueuedEvents<AccountAnnouncer, AccountAnnouncer>();
        builder.Services.AddScopedWithQueuedEvents<AccountCredentials, AccountCredentials>();
        builder.Services.AddScopedWithQueuedEvents<ISignInService, SignInService>();
        builder.Services.AddScoped<IPasswordService, PasswordService>();
        builder.Services.AddScopedWithQueuedEvents<IRegistrationService, RegistrationService>();
        builder.Services.AddScopedWithQueuedEvents<IAccountDeletionService, AccountDeletionService>();
        builder.Services.AddScoped<IAccountProfileService, AccountProfileService>();
        // Tenant administration publishes once its change has committed, through the queued bus, so a
        // broker outage cannot turn a change that happened into a 500. Access control publishes only
        // through TenantAnnouncer, so it has no bus of its own.
        builder.Services.AddScopedWithQueuedEvents<TenantAnnouncer, TenantAnnouncer>();
        builder.Services.AddScopedWithQueuedEvents<ITenantService, TenantService>();
        builder.Services.AddScoped<IAccessControlService, AccessControlService>();
        builder.Services.AddScoped<IWorkspaceProvider, WorkspaceProvider>();
        builder.Services.AddSingleton<WorkspaceCreatedOutbox>();
        builder.Services.AddScopedWithQueuedEvents<IWorkspaceService, WorkspaceService>();
        builder.Services.AddScoped<IWorkspaceAccessResolver, WorkspaceServiceAccessResolver>();
        builder.Services.AddScoped<IAuditWorkspaces, AuditWorkspaces>();
        builder.Services.AddScoped<ITenantPlanProvider, TenantPlanProvider>();
        builder.Services.AddScoped<ITenantPlanService, TenantPlanService>();
        builder.Services.AddPlanCatalog(builder.Configuration);
        builder.Services.AddScoped<ITenantLimits, TenantLimits>();
        builder.Services.AddScoped<ITenantUsageService, TenantUsageService>();
        // Changes the platform admin host asks for, each with its staff audit row in the auth database.
        builder.Services.AddStaffActions("AuthDBConnection");
        builder.Services.AddScoped<IAdminTenantService, AdminTenantService>();
        builder.Services.AddScoped<IStaffUserProvider, StaffUserProvider>();
        builder.Services.AddScoped<IAdminUserService, AdminUserService>();
        builder.Services.AddScopedWithQueuedEvents<IAdminMemberService, AdminMemberService>();
        builder.Services.AddScoped<IAdminFreezeService, AdminFreezeService>();
        builder.Services.AddScoped<IOutboxWriter, OutboxWriter>();
        builder.Services.AddScoped<ITenantPlanReview, TenantPlanReview>();
        // Payments: the provider's checkout, portal and webhooks (Docs/Billing.md, Payments). Off until the
        // provider's API key and webhook secret are set; the products sold come from Billing:Payments.
        builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection(BillingOptions.SectionName));
        var dodoOptions = DodoOptions.From(builder.Configuration);
        dodoOptions.EnsureValid();
        builder.Services.AddSingleton(Options.Create(dodoOptions));
        builder.Services.AddHttpClient<IPaymentGateway, DodoPaymentGateway>(client =>
        {
            client.BaseAddress = dodoOptions.ResolveBaseAddress();

            // The handler times calls out instead, as a provider failure the callers handle (a 503).
            client.Timeout = Timeout.InfiniteTimeSpan;
            if (dodoOptions.ApiKey is { } apiKey)
            {
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            }
        }).AddHttpMessageHandler(() => new ProviderTimeoutHandler(TimeSpan.FromSeconds(30)));
        builder.Services.AddScoped<ITenantBillingProvider, TenantBillingProvider>();
        builder.Services.AddScoped<TenantBillingSync>();
        builder.Services.AddScoped<ITenantBillingService, TenantBillingService>();
        builder.Services.AddScoped<IBillingWebhookService, BillingWebhookService>();
        builder.Services.AddHostedService<SubscriptionReviewWorker>();
        builder.Services.AddScoped<BillingReconcile>();
        builder.Services.AddHostedService<BillingReconcileWorker>();
        builder.Services.AddScoped<IBillingNotifier, BillingNotifier>();
        builder.Services.AddHostedService<BillingNoticeWorker>();
        builder.Services.AddHostedService<BillingNoticeMailSender>();
        builder.Services.AddHostedService<PaymentGatewayCheck>();
        builder.Services.AddScoped<ICredentialRetentionProvider, CredentialRetentionProvider>();
        builder.Services.AddHostedService<CredentialRetentionService>();
        builder.Services.AddHttpContextAccessor();

        // Mail. Both option types bind from Auth:Email - the SMTP half describes the relay, the
        // AuthEmailOptions half describes what the messages say and where their links point. The
        // relay is this host's own: sharing WorkflowEngine:Email would mean a workflow author's
        // misconfiguration could take password resets down with it.
        EmailOptions relay = builder.Configuration.GetSection("Auth:Email").Get<EmailOptions>() ?? new EmailOptions();

        // A send that can outlast the billing mail sender's lease reserve could still be running when
        // another instance takes the same mail.
        if (relay.SendTimeout <= TimeSpan.Zero || relay.SendTimeout >= BillingNoticeMailSender.LeaseReserve)
        {
            throw new InvalidOperationException($"Auth:Email:SendTimeout must be above zero and below {BillingNoticeMailSender.LeaseReserve}; it is {relay.SendTimeout}.");
        }

        // Checked here rather than on the first send: a malformed from-address fails every message the
        // same way, which would read as a broken relay.
        if (relay.IsConfigured && !MailAddress.TryCreate(relay.FromAddress, out _))
        {
            throw new InvalidOperationException("Auth:Email:FromAddress is not a valid address.");
        }

        builder.Services.AddSingleton(Options.Create(relay));
        builder.Services.AddSingleton(Options.Create(builder.Configuration.GetSection("Auth:Email").Get<AuthEmailOptions>() ?? new AuthEmailOptions()));
        builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
        builder.Services.AddSingleton<OutboundMailQueue>();
        builder.Services.AddSingleton<IAuthMailer, QueuedAuthMailer>();
        builder.Services.AddSingleton(Options.Create(builder.Configuration.GetSection("Auth:MailCooldown").Get<MailCooldownOptions>() ?? new MailCooldownOptions()));
        builder.Services.AddSingleton(sp => new MailCooldown(
            sp.GetRequiredService<IOptions<MailCooldownOptions>>(),
            sp.GetService<IConnectionMultiplexer>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<MailCooldown>>()));
        builder.Services.AddSingleton<SecurityNotices>();
        builder.Services.AddHostedService<OutboundMailDispatcher>();
        builder.Services.AddSingleton(Options.Create(builder.Configuration.GetSection("Auth:SignUpChallenge").Get<SignUpChallengeOptions>() ?? new SignUpChallengeOptions()));
        builder.Services.AddSingleton(sp => new SignUpChallenges(
            sp.GetRequiredService<IOptions<SignUpChallengeOptions>>(),
            sp.GetService<IConnectionMultiplexer>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<AuthMetrics>(),
            sp.GetRequiredService<ILogger<SignUpChallenges>>()));
        var breachedPasswordOptions = builder.Configuration.GetSection("Auth:BreachedPasswordCheck").Get<BreachedPasswordOptions>() ?? new BreachedPasswordOptions();
        builder.Services.AddSingleton(Options.Create(breachedPasswordOptions));
        builder.Services.AddHttpClient<IBreachedPasswords, PwnedPasswordsClient>(client =>
        {
            client.BaseAddress = new Uri(breachedPasswordOptions.BaseUrl);
            // HIBP asks every caller to name itself.
            client.DefaultRequestHeaders.UserAgent.ParseAdd(PwnedPasswordsClient.UserAgent);
        });
        builder.Services.AddSingleton(Options.Create(builder.Configuration.GetSection("Auth:RefreshCookie").Get<RefreshCookieOptions>() ?? new RefreshCookieOptions()));
        builder.Services.AddSingleton<RefreshTokenCookie>();

        builder.AddWbsktTelemetry(AuthMetrics.MeterName, QueuedEventBus.MeterName, OutboxDispatcher.MeterName);

        // Event Bus
        builder.Services.AddRabbitMqEventBus(builder.Configuration, consumerAssemblies: [typeof(Program).Assembly]);

        // Invitations, member and workspace changes record who made them and from where, as the
        // management host's actions do; the queued bus stamps the same way (see ActorStampingEventBus).
        builder.Services.AddSingleton<IRequestOriginAccessor, HttpRequestOriginAccessor>();
        builder.Services.AddActorStampingEventBus();

        // Registered after the bus so it stops first, and can still send what is queued while stopping.
        builder.Services.AddHostedService<QueuedEventDispatcher>();

        // Events written to the auth database in the same transaction as the change they announce
        // (a workspace delete); also after the bus, for the same reason.
        builder.Services.AddEventOutbox("AuthDBConnection");

        // Startup Tasks
        builder.Services.AddTransient<IStartupTask, FolderInitializationStartupTask>();

        builder.Services.AddAuthentication(x =>
        {
            x.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            x.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddWbsktJwtBearer();

        // Default-deny: the host that owns tenants, roles and permissions must not ship an endpoint
        // anonymous by accident. Sign-in and the other public calls say [AllowAnonymous].
        builder.Services.AddWbsktProblemDetails();
        builder.Services.AddDefaultDenyAuthorization();

        // With credentials, so a console on another origin can send the refresh cookie (see RefreshTokenCookie).
        builder.Services.AddWbsktCors(builder.Configuration, builder.Environment);
        builder.Services.AddWbsktForwardedHeaders(builder.Configuration);

        // Partitioned on the caller's IP, which the forwarded headers have already resolved to the real
        // client address rather than Traefik's. Unauthenticated endpoints have no better partition
        // key available, so this is a brake on bulk attempts rather than per-account lockout.
        //
        // Three buckets, so routine traffic cannot spend the credential budget: on a shared office
        // address, people signing out or following a verification link must not lock their
        // colleagues out of signing in. In memory, which is right for one replica; a second auth
        // replica needs a Redis-backed limiter, or each replica allows the full budget.
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectWithProblem();

            // Across every caller, not per IP: how many requests that hash a password may be in
            // progress at once (see HashesPasswordAttribute). A coarse queue only: PasswordHashing
            // limits the hashes themselves, so this is set well above that and only bounds how many
            // wait for it, turning a flood into fast 429s.
            var hashingPermits = builder.Configuration.GetValue("RateLimiting:PasswordHashing:PermitLimit", Environment.ProcessorCount * 8);
            var hashingQueue = builder.Configuration.GetValue("RateLimiting:PasswordHashing:QueueLimit", 20);
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                httpContext.GetEndpoint()?.Metadata.GetMetadata<HashesPasswordAttribute>() is null
                    ? RateLimitPartition.GetNoLimiter(string.Empty)
                    : RateLimitPartition.GetConcurrencyLimiter("password-hashing", _ => new ConcurrencyLimiterOptions
                    {
                        PermitLimit = hashingPermits,
                        QueueLimit = hashingQueue,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                    }));

            // Everything that checks or sets a password, and register, which creates an account.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.Authentication, "Authentication", defaultPermitLimit: 10);

            // Refresh and logout. Access tokens last minutes, so every signed-in console refreshes
            // several times an hour, and a shared office address would otherwise spend the login
            // budget on routine refreshes. Neither costs a password hash and both need a 64-byte
            // random token, so there is nothing for a tighter limit to protect.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.TokenRefresh, "TokenRefresh", defaultPermitLimit: 120);

            // Verify-email and resend-verification. Resend sends mail, so it stays tight; the
            // per-address cooldown (MailCooldown) is what protects the recipient.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.EmailVerification, "EmailVerification", defaultPermitLimit: 10);

            // Fetching a sign-up challenge. Costs one HMAC, but a person needs one per attempt, so a
            // caller asking for more than this is not signing up by hand.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.SignUpChallenge, "SignUpChallenge", defaultPermitLimit: 30);

            // Reading an invitation before sign-in: one per opened invite link, and a reload or two.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.InvitationPreview, "InvitationPreview", defaultPermitLimit: 30);

            // A payment provider's webhooks: anonymous and signed. Generous for its retry bursts after an
            // outage; only a flood reaches the limit, and the provider delivers a refused event again.
            options.AddPerIpPolicy(builder.Configuration, RateLimitPolicies.BillingWebhooks, "BillingWebhooks", defaultPermitLimit: 600);

            // A tenant's invoices and their PDFs, each a live call to the payment provider. Paging
            // through a year and downloading a few fits easily; a page reloading in a loop does not.
            options.AddPerRouteValuePolicy(builder.Configuration, RateLimitPolicies.BillingProviderReads, "BillingProviderReads", "tenantRef", defaultPermitLimit: 30);
        });

        // Signed-in callers (tenant and workspace administration, changing a password): a budget per
        // user (see UserRateLimiter), after authentication.
        builder.Services.AddUserRateLimit(builder.Configuration);

        // Readiness probes. The bus check is registered by AddMassTransit itself (masstransit-bus,
        // tagged "ready"), so only SQL needs adding here.
        builder.Services.AddHealthChecks().AddSqlServerCheck("AuthDBConnection");

        // Tenant and workspace actions declare their permissions; these filters resolve the scope once
        // and refuse the request before it reaches the action.
        builder.Services.AddControllers(options =>
        {
            options.Filters.Add<TenantPermissionFilter>();
            options.Filters.Add<WorkspacePermissionFilter>();
        });
        builder.Services.AddWbsktJson();

        builder.Services.AddCustomOpenApi();

        var app = builder.Build();

        // Start the metrics pipeline before anything builds AuthMetrics, whose zero points for the
        // alerted series are recorded in its constructor and are lost with no listener attached.
        app.Services.GetService<MeterProvider>();

        // Loud, at startup, every time. A control that can be switched off from configuration is only
        // safe if turning it off is impossible to do quietly.
        if (!app.Services.GetRequiredService<IOptions<AuthEmailOptions>>().Value.RequireVerifiedEmailForSignIn)
        {
            app.Logger.LogError(
                "Auth:Email:RequireVerifiedEmailForSignIn is false: accounts can sign in without confirming their address. " +
                "This is intended for local development and the end-to-end suite only.");
        }

        // Built now so a malformed Auth:SignUpChallenge:Key stops startup rather than every sign-up.
        app.Services.GetRequiredService<SignUpChallenges>();

        await app.RunStartupTasksAsync();

        app.UseUnversionedApiAliases();
        app.UseWbsktPipeline();

        if (app.Configuration.IsApiDocsEnabled(app.Environment))
        {
            // API docs (on in Development, opt-in elsewhere via ApiDocs:Enabled) are exempt from the
            // default-deny fallback policy.
            app.MapOpenApi().AllowAnonymous();

            app.MapCustomScalarApiReference();
        }

        app.MapWbsktHealthChecks();
        app.MapWbsktJwks();
        app.MapControllers();

        await app.RunAsync();
    }
}
