namespace Wbskt.Infrastructure;

public static class RateLimitPolicies
{
    /// <summary>
    /// Applied to the credential endpoints — login, register, change-password, forgot-password and
    /// reset-password. These are reachable from the internet and each one costs a password hash or a
    /// database write, so they are the natural target for credential stuffing and sign-up spam.
    /// </summary>
    public const string Authentication = "authentication";

    /// <summary>
    /// The refresh-token exchange and logout. Separate from <see cref="Authentication"/> because
    /// short-lived access tokens make refreshing routine traffic rather than a credential attempt,
    /// and signing out must not spend the budget a colleague on the same address needs to sign in.
    /// </summary>
    public const string TokenRefresh = "token-refresh";

    /// <summary>
    /// verify-email and resend-verification. Separate from <see cref="Authentication"/> so following
    /// a verification link cannot lock anyone out of signing in.
    /// </summary>
    public const string EmailVerification = "email-verification";

    /// <summary>
    /// Issuing sign-up proof-of-work challenges. Its own bucket so a script fetching challenges in a
    /// loop cannot spend the refresh budget that signed-in consoles on the same address need.
    /// </summary>
    public const string SignUpChallenge = "signup-challenge";

    /// <summary>
    /// Reading an invitation by its token before signing in. Anonymous, so it is held to what a person
    /// opening an invite link needs; the token is 32 random bytes, so this stops a flood, not a guess.
    /// Partitioned per IP.
    /// </summary>
    public const string InvitationPreview = "invitation-preview";

    /// <summary>
    /// A payment provider's webhooks. Anonymous, proven by a signature that is cheap to check; the budget
    /// is generous enough for the provider's retry bursts and only stops a flood. Partitioned per IP.
    /// </summary>
    public const string BillingWebhooks = "billing-webhooks";

    /// <summary>
    /// A tenant's invoices, read live from the payment provider. Each one is a call on the same API key
    /// that checkout and the webhook sync use, so a page left reloading must not spend the provider's rate
    /// limit for them. Partitioned per tenant, from the route's <c>tenantRef</c>.
    /// </summary>
    public const string BillingProviderReads = "billing-provider-reads";

    /// <summary>
    /// Client enrollment by registration PIN. Anonymous by necessity - the client has no credential
    /// yet - and the PIN is the only thing standing between the internet and a client in someone's
    /// workspace, so guessing at it has to be slow. Partitioned per IP.
    /// </summary>
    public const string ClientRegistration = "client-registration";

    /// <summary>
    /// Client login with its client secret. Anonymous like enrollment, but a secret is far longer
    /// than a PIN and a whole fleet behind one NAT logs in after every restart, so the budget is
    /// generous: it stops a runaway loop or a flood, not a fleet. Partitioned per IP.
    /// </summary>
    public const string ClientLogin = "client-login";

    /// <summary>
    /// Testing an integration. Each test reaches out to someone else's service (a bot API, a mail
    /// relay) with a workspace's credential, so a runaway console or script must not turn the engine
    /// into a flood against it. Partitioned per workspace, and spent only by a member holding the
    /// permission (the management host's WorkspaceRateLimitFilter).
    /// </summary>
    public const string IntegrationTest = "integration-test";

    /// <summary>
    /// CSV exports (the event log, a client's readings). Each one reads up to 100,000 rows and holds a
    /// database connection while it streams them, so a script fetching one in a loop is held to a few
    /// a minute. Partitioned per workspace, and spent only by a member holding the permission.
    /// </summary>
    public const string Export = "export";
}
