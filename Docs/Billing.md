# Plans and billing

How Wbskt knows what each account may use. The build plan and the open work are tracked under #167.

## Plans

A **tenant** (an account) is on one plan. Every limit is pooled across the tenant's workspaces: a Maker
tenant with three workspaces has 100 clients between them, not 100 each.

| Limit | Free | Maker | Pro | Team | Business |
|---|---|---|---|---|---|
| Price | $0 | $5 / month or $50 / year | $24 / month or $240 / year | $99 / month or $990 / year | $0.15 / client / month, at least 2,000 clients ($300 a month), yearly by invoice |
| Clients | 20 | 100 | 500 | 2,000 | 2,000, then the contract's |
| Messages a month | 1.5 M | 10 M | 50 M | 200 M | 100,000 per client |
| Workflow credits a month | 2,000 | 25,000 | 150,000 | 600,000 | 300 per client |
| Runs going at once | 20 | 100 | 200 | 200 | 200 |
| Workspaces | 1 | 3 | 10 | 25 | 50 |
| Members | 1 | 3 | 10 | 25 | 50 |
| Raw readings kept | 3 days | 7 days | 7 days | 7 days | 90 days |
| Hourly readings kept | 30 days | 1 year | 2 years | 2 years | 2 years |
| Run history kept | 7 days | 14 days | 30 days | 30 days | 90 days |

Every self-serve plan costs about $0.05 a client at its limit, and yearly is two months free. Business
sells what self-serve can't: longer history, a contract and invoices, and overage in place of the
throttle. It is not sold until the two-VM setup is live, since an uptime target needs failover. The
reasoning, with margins, is in #698.

The table is `PlanCatalog.BuiltIn` (`Wbskt.Infrastructure/Billing`). Two layers can change it without a
release, each replacing only the fields it sets:

1. **Configuration**, for every tenant on a plan: `Billing:Plans:{Plan}:{Limit}`, for example
   `Billing:Plans:Free:Clients = 25`. A negative value stops the host at start. Each host reads it
   itself, so set it alike on all of them. The month's workflow credits are the exception: the
   management host writes them onto each workspace's plan copy (`dbo.WorkspaceAccounts.CreditsPerMonth`),
   and both `dbo.Run_Start` and `dbo.RunCounters_TryCharge` read them from there, so a run is held to
   one allowance from start to end whatever the engine's own configuration says.
2. **A tenant's overrides**, for a negotiated Business contract: `limitOverrides` on the tenant's plan.
   The operator action takes the contract's client count (`contractClients`, at least 2,000) and
   derives its clients, messages and credits from it (`BusinessContract`), so a contract cannot be
   priced on one count and sized on another. The catalog's Business row is the 2,000-client contract.

## Where the plan lives

```
auth DB                                   main DB
dbo.Tenants.PlanCode ──(copy)──────────►  dbo.WorkspaceAccounts (one row per workspace)
         PlanLimitOverrides                        │
         PlanRevision                              ▼
                                          IWorkspacePlans  (engine, management, gateway)
```

- **The auth host owns the plan** (`dbo.Tenants`). `PUT /api/internal/tenants/{tenantRef}/plan` changes
  it through `TenantPlanService`, which the payment webhook's sync (`TenantBillingSync`) calls too. A change raises
  `PlanRevision` and writes `TenantPlanChangedEvent` to the outbox in the same transaction
  (`dbo.TenantPlan_Set`). A change worked out from a stale read is refused, and asking for the plan
  already held is a no-op, so a webhook delivered twice is harmless.
- **Every plan records who set it** (`PlanSource`): `Default` (Free, never paid for), `Subscription`
  (a paid subscription's plan) or `Operator` (set by an operator, optionally until `PlanEndsAt`). An
  operator's plan outranks a subscription while it holds: billing leaves it alone until its end date
  passes, and then puts the tenant back on whatever its subscription pays for (Free when nothing).
  Staff can end one early from the platform admin (`…/plan/end`): its end is set to now and billing
  reviews the tenant at once, or at the hourly review if the provider cannot be reached.
- **The main database holds a copy per workspace** (`dbo.WorkspaceAccounts`), because the hosts that
  enforce limits read the main database and must not call the auth host on every client message or
  run start. `TenantId` on the copy is what lets pooled limits be counted there.
- **The management host keeps the copies** (`WorkspaceAccountSync`), always reading the current plan
  from `GET /api/internal/workspaces/accounts` rather than trusting an event's contents:
  - `TenantPlanChangedHandler` re-copies the tenant's workspaces after a plan change;
  - `WorkspaceCreatedAccountHandler` copies a new workspace at once;
  - `WorkspaceAccountSyncWorker` copies every workspace at start and every
    `Billing:AccountSyncInterval` (15 minutes), the backstop for anything an event missed.
  A copy is only replaced by one at the same or a later `PlanRevision` (`dbo.WorkspaceAccount_Upsert`),
  so events and syncs can land in any order.
- **Readers** use `IWorkspacePlans` (`AddWorkspacePlans`), which caches a plan for one minute. A
  workspace with no copy yet is on Free, the plan every tenant starts on. So a plan change reaches
  every host within about a minute of the event being handled.
- Retiring a deleted workspace (`dbo.Workspace_Retire`) keeps its copy and marks it (`RetiredAt`). The
  month it was part of still counts what it spent: the tenant's credits and messages are summed through
  the copies, so removing it handed the month's usage back, and deleting a workspace and making another
  reset both meters. The retention sweeps also go on reaching its readings and runs; the run sweep deletes its finished runs at once. It adds nothing to
  the counts of clients and runs going, as it has none left, and it is not read for the tenant's plan
  or listed for message warnings. A sync that updates the copy leaves the mark alone; one that arrives
  after a retire that found no copy inserts an unmarked row, which is harmless, since the workspace
  holds nothing live to count. The management host's daily deleted-workspace sweep prunes a retired
  copy once nothing reads it (`dbo.WorkspaceAccount_DeleteRetired`): it was retired before last month,
  its workspace used no credits or messages this month or last, no Business invoice month still
  worked out live would sum its messages (a month not closed in which its tenant was on Business, or
  any month not closed while its tenant is on Business now), and none of its runs or readings are left. Readings stay out of it afterwards because every
  client a retire leaves is revoked or rejected, and `dbo.ClientReadings_InsertBatch` drops their
  reports, as it drops a report a client sent just before a user revoked it. A sync that read the workspace before its delete and wrote after the prune, a month or more
  later, would put back an unmarked copy; the auth host deletes the workspace row first, so that needs a
  page held for over a month, and is not guarded against (the copy would then also be listed for credit
  expiry warnings again).

## Enforcing the limits

| Limit | Checked in | Refused with |
|---|---|---|
| Clients | `dbo.Client_Create` (registration) and `dbo.Client_UpdateStatuses` (approval) | 50025, **409** `PLAN_CLIENT_LIMIT_REACHED` |
| Runs going at once | `dbo.Run_Start` | 50026; a trigger's dispatch reads `Refused`, a test run or a manual run is **409** `PLAN_RUN_LIMIT_REACHED` |
| Messages a month | `MessageAllowanceMonitor`, then each socket host | Free at 1×, Maker and Pro at 2×, Team at 1.5×, Business never: each client held to one message a minute until the 1st (see Messages) |
| Workflow credits a month | `dbo.Run_Start` | 50033; a trigger's dispatch reads `Refused`, a test run or a manual run is **409** `PLAN_CREDIT_LIMIT_REACHED` |
| A workspace's credit cap | `dbo.Run_Start` | 50034; a trigger's dispatch reads `Refused`, a test run or a manual run is **409** `WORKSPACE_CREDIT_CAP_REACHED` |
| (a start that waits too long for a lock) | `dbo.Run_Start` | 50035; retried, then a trigger's event is redelivered and a test run or a manual run is **503** `WORKSPACE_BUSY` |
| Workspaces | `dbo.Workspace_Create` (auth database) | 50030, **409** `PLAN_WORKSPACE_LIMIT_REACHED` |
| Members | `dbo.TenantInvitation_Accept`, and `dbo.TenantInvitation_Create` up front | 50031, **409** `PLAN_MEMBER_LIMIT_REACHED` |
| Free tenants an account has to itself (one; the seeded default tenant aside) | `dbo.Tenant_Create` | 50036, **409** `TENANT_FREE_LIMIT_REACHED` |

Workspaces and members live in the auth database beside the plan, so the auth host reads the tenant's
limits there (`ITenantLimits`) and the procedure counts under a lock on the tenant's row. A member is
every row of `dbo.TenantMembers`, suspended or not; a pending invitation is not one until it is accepted.

For clients and runs, a caller reads the workspace's plan through `IWorkspacePlans` and passes the limit to the procedure as a
`PlanCeiling` (the limit and the tenant). The procedure counts across `dbo.TenantWorkspaces`, the
workspace itself plus every workspace whose copy names the same tenant, under an application lock from
`dbo.PlanLimitLockResource`: one lock per limit and tenant, so concurrent starts or approvals one short
of the limit in two of a tenant's workspaces cannot both pass. A workspace whose copy has not arrived
has no tenant yet, so it is counted, and locked, on its own against Free's limit until the copy lands.

A limit only refuses what would go past it. After a downgrade, clients and runs already over the new
limit stay as they are; registrations, approvals and starts are refused until the tenant is back under it.

## Credits

A run's steps charge its own counter (`dbo.RunCounters_TryCharge`, against the run's budget), so the hot
path never touches a shared row. The engine's `CreditUsagePoster` (every 10 s, leader only) moves what
each run consumed since it last posted into the ledger, `dbo.WorkspaceCreditUsage` (credits per workspace
per UTC day), through `dbo.RunCredits_Post`. A run's `PostedCredits` moves in the same statement that
reads its delta, so a repeated or retried post adds nothing, and the ledger adds up exactly to what the
runs consumed. `dbo.Run_DeleteRetired` posts anything a run had left before deleting it, so the ledger
outlives the runs.

A step is charged before each attempt it makes, so retries by its policy are each paid for. A step the
engine was running when it stopped (a crash, or a deploy) is not charged again when its branch is
recovered: a step with an effect outside the run finds its attempt already claimed, and a replay-safe step
is known by the recovery. A free step (cost 0) makes no charge at all.

`dbo.Run_Start` works out what the tenant has left of its credits for the calendar month (UTC): the plan's
`CreditsPerMonth` less what the plan itself has covered (the ledger less what was drawn from grants as it
was posted, `dbo.TenantCreditMonths`), never below zero, plus what the tenant's grants still hold, less
what its runs consumed and have not posted yet, ended or not (`RunCounters.HasUnposted`, set by each charge
and cleared by the post), so a run that ends between two posts still counts. It refuses the start (50033) when nothing is
left, and otherwise cuts the new run's budget to what is. What is left is held exactly, as a workspace cap
is (below): the start works it out under an application lock per tenant
(`plan-limit:credits:tenant:{tenantId}`, `dbo.TenantCreditsLeft`), less the unspent budget of each root run
going in the tenant's workspaces (`dbo.TenantCreditsReserved`), so two starts cannot both take the same
remainder. A start whose own cost is more than what is left is refused too. So that one run does not hold
the whole remainder away from the next, the cut budget is the run's ceiling and the run is given a lease
of it: the allowance shared among as many runs as the plan lets go at once (at least twenty), so runs
parked for days cannot hold the month while the plan would let more start, and no more than a twentieth
of what is left, so late in the month they hold less (at least the start cost;
`RunCounters.CreditAllowance`, `CreditLease`). When a charge would pass the lease,
`dbo.RunCounters_TryCharge` takes the same lock and extends it by what the charge needs (at least another
lease), up to the ceiling and what the tenant has left, or refuses the charge (`OutOfCredits`). It reads
the tenant and its allowance from the plan copy as it is then (`dbo.PlanCreditsRefusedAt`), so a run
going through a downgrade is held to the smaller plan; an upgrade lets it extend against the larger
allowance but never past the ceiling it started with. Runs going at once therefore never spend
past the month's credits between them, and a run already going stops at its own budget or at what the
tenant has left, whichever comes first. A run started before leasing came in holds none of the allowance
and keeps its whole budget.

**Business runs past its credits.** On Business the engine passes `dbo.Run_Start` twice the plan's
`CreditsPerMonth` (`PlanCredits.RunsRefusedAt`, `BusinessContract.CreditOverageMultiple`), so a
customer's alarms keep running near month end and a runaway loop still stops. Past the allowance its
credit packs are drawn first, as on every plan; what the plan covered past `CreditsPerMonth` is invoiced
at $0.50 per 1,000 credits. A workspace cap is still held exactly. The 80% and 100% notices go out as on
every plan, and on Business they say the runs carry on, what the overage costs and where runs stop.

**Overage report.** `GET /api/internal/billing/business-overage?year=&month=` on the management host
(shared internal key, backend network only) lists each Business tenant's month: messages from the meter
(`dbo.WorkspaceMessageUsage`) against `MessagesPerMonth`, credits the plan covered
(`dbo.TenantCreditMonths`, Posted less what packs paid for) against `CreditsPerMonth`, and the amount at
the contract's rates ($1 per million extra messages, $0.50 per 1,000 extra credits, rounded to the cent).
Each month is closed once and read as it was closed from then on (`dbo.BusinessMonth_Close`,
`dbo.BusinessTenantMonths`, `dbo.BusinessMonths`), so a contract that ends or changes later, or a
workspace deleted later, does not change what a month owes. `BusinessUsageWorker` (every
`Billing:BusinessUsageInterval`, 15 minutes) records the tenants on Business now against the month with
their contract as it stands (`dbo.BusinessTenantMonth_Track`), so a contract whose `endsAt` falls in the
month, which moves its tenant off Business by itself, is still billed for that month with the contract
it was last seen on. A tenant seen only in a month's first two hours and not on Business at the close is
left out: that is a contract that ended with the month before, seen until the auth host's hourly review
moved it and the copy followed. `Billing:BusinessMonthCloseDelay` (a day) after the month ends, the
worker closes it, or the first report asked for it after that does; until then the report works the
month out as it stands and says `closed: false`. Client messages count on the day they were sent, so
ones the meter takes in after the close (an outage longer than the delay) are left off that month's
invoice; credits are posted on the day the poster runs, so a late post lands in the next month instead.
A month is its tracked tenants plus any tenant on Business now whose plan copy has not changed since
before the month ended (one a tick missed). A month the worker first ran partway through closes with the tenants seen from then on (`BusinessMonths.TrackedFrom`), plus those still on Business at the close. A month before the worker first ran is never closed: who was
on Business in it cannot be known, so it is worked out as it stands each time, from the tenants on
Business now. Messages are summed from the meter through every workspace the tenant has had, deleted
ones included, since a deleted workspace's copy is kept (`RetiredAt`) while a month not closed
would still sum its messages. A tenant on Business for part of
a month is billed for the whole month's use against its contract; there is no proration.

Starts that take a place already held (a queued event's replay, a run replacing those it cancels) skip
the limit on runs going at once, but not the month's credits: a replay after the credits ran out is
refused like any other start. A sub-workflow child is not checked at all. Its start is paid by the
sub-workflow step that starts it: the step's price is charged as any step's is, and a run's start in a
second budget-checked charge just before the child is started, once nothing else can refuse it, so a step
that starts no child pays only for itself and children started at the edge of a budget or a cap cannot
pass it. It spends from its root run's
budget (`dbo.RunCounters.BudgetRunId`): its charges add to its own `CreditsConsumed`, which is what is
posted, and to the root's `ChildCreditsConsumed`, and `dbo.RunCounters_TryCharge` holds the root's own
and its children's charges together to the root's budget. When the month runs out (the account's credits,
or a workspace's cap), a run going stops at its next step that needs a lease extension, whether that is
its own step or a child's: the child's charge is refused through the root's lease, and the root run ends
`OutOfCredits` with its children (#953). The allowance and the cap are held exactly; neither is exceeded
to finish a run.

**Workspace caps.** An owner can hold one workspace to a monthly credit cap
(`PUT …/workspaces/{workspaceRef}/credit-cap`, `billing.manage`; `dbo.WorkspaceCreditCaps`). Every
workspace still draws on the one shared pool, and the caps may add up to more than the allowance.
`dbo.Run_Start` checks the cap after the tenant's allowance and holds it exactly: under an application
lock per workspace (`credit-cap:{workspaceId}`), it counts what the workspace spent this month, posted or
not (`dbo.WorkspaceCreditsSpent`), plus the unspent budget of each of its running root runs
(`dbo.WorkspaceCreditsReserved`), and refuses with 50034 (**409** `WORKSPACE_CREDIT_CAP_REACHED` on a test
run) when what is left would not cover the start's own cost. Otherwise it cuts the run's budget to the
smaller of the two remainders. That remainder is the run's ceiling, not its budget: so that one run
going does not hold the whole cap away from the next, a capped run's budget is leased, a twentieth of the
cap (or its start cost, if more) at a time (`dbo.RunCounters.BudgetCeiling`). When a charge would pass the
lease, `dbo.RunCounters_TryCharge` takes the same lock and extends it by what the charge needs (at least
another twentieth), up to the ceiling and what the cap still has free, or refuses the charge
(`OutOfCredits`) and takes nothing. A run cannot charge past its budget, so the workspace cannot pass its
cap, however many runs it starts at once. With the cap removed, a lease extends straight to its ceiling.
Setting a cap brings the workspace's runs already going under it too (`dbo.WorkspaceCreditCap_Set`, under
the same lock): each one's budget is cut to what it has spent, one started with no cap keeps its whole
budget as its ceiling, and its next charge is extended from what the cap has left, so a run looping when
the owner sets a cap stops at the cap rather than at its own budget. Charges already under way as the
budget is cut (one per branch charging at that moment) can still land, never past the budget the run held
before. A start reads the cap row with `HOLDLOCK` and the set writes it first, so no run starts under the
old cap once the new one is in. Lowering a cap below what was already spent refuses new runs at once,
and the response says so (`capReached`). After it posts, `CreditUsagePoster` raises
`WorkspaceCreditCapReachedEvent` for each of 80% and 100% of its cap a workspace's posted spend has
reached and was not yet told of (see the notices below).
Staff can set or clear a cap from the platform admin (`PUT /api/internal/admin/workspaces/{workspaceRef}/credit-cap`
on the management host): the same service and procedure, with a staff audit row in the main database
committed in the same transaction. Its `WorkspaceCreditCapSetEvent` is sent only once that transaction has
committed, and not again for a replayed request. The event carries no actor, so the workspace sees the change
without a name on it.

**Busy.** The locks a start can wait on (the tenant's run limit, its credits and a workspace's cap) give up after five
seconds with 50035 rather than hold an inbound request and a pooled connection. A start also reads a
workspace's cap row under a shared lock, which waits while a cap is being set; the set holds that row
while it waits up to two seconds for the cap's lock and then cuts the runs going. (A lease extension, which is not on an inbound
request, waits up to 30 seconds for each of the tenant's credits lock and the cap's lock, in that order, before it fails its step with 50035; each holds its lock for one short transaction, so a wait that long means the database is in trouble. Setting a cap
answers **503** `WORKSPACE_CREDIT_CAP_BUSY` with `Retry-After` when the cap's lock is not free within two
seconds, a row it needs is not free within five (1222), or it loses a deadlock, which it is set up to
lose rather than the engine.) `RunStarter` tries again twice (after 50 ms, then 200 ms), then throws
`RunStartBusyException`: a trigger's event goes back to the queue to be redelivered, and a test run
or a manual run answers **503** `WORKSPACE_BUSY` with `Retry-After`. A busy start is never read as a full plan. Each one counts on `wbskt_workflow_run_starts_busy_total`
(`outcome` is `retried` or `gave_up`).

A refused trigger is reported once per workflow and limit per minute as `WorkflowTriggerRefusedEvent`,
whose `reason` is `ActiveRunLimit`, `CreditLimit` or `WorkspaceCreditCap`.

**Top-ups.** Credits bought on top of the plan are grants (`dbo.TenantCreditGrants`): a number of credits
for a tenant, spendable until it expires (12 months for a credit pack), recorded once per source and
reference (`TenantCreditsGrantedEvent`, from the auth host's outbox, so a replayed payment adds nothing)
and revoked by a refund (`TenantCreditGrantRevokedEvent`). `dbo.Run_Start` adds what the tenant's live
grants still hold (`dbo.TenantCreditGrantBalance`) to the plan's monthly credits, so a tenant runs past the
plan until the grants are spent too. The plan's credits are spent first, and the grants are drawn as the
credits are posted: `dbo.RunCredits_Post` (and `dbo.Run_DeleteRetired`, which posts a deleted run's last
credits) calls `dbo.TenantCreditGrants_Draw` with what each tenant posted. It draws only the part of the
post that takes what the plan has covered this month (posted less drawn, as `dbo.Run_Start` counts it)
past the plan's allowance (`WorkspaceAccounts.CreditsPerMonth`, from the catalogue) in force at that
moment, so after an upgrade the larger plan covers what it now allows before any grant is drawn again, from the grants live then (not revoked, held or expired), soonest to expire first,
and records the month's posted and drawn totals in `dbo.TenantCreditMonths`. A month's posted total is
seeded from the ledger on the tenant's first post in it, so it is right after a deploy mid-month. A
downgrade draws only from what is posted after it, and a grant that expired is never drawn from, so the
balance a start reads is always current. A revoked grant's drawn credits stay drawn; only what it still
held stops counting.

**Reconcile.** Grants reach the main database only through those events, so the management host's
`CreditGrantReconcileWorker` (every `Billing:CreditGrantReconcileInterval`, 1 hour) reads the credit packs
bought that have not expired from the auth host (`GET /api/internal/billing/credit-purchases?expiresAfter=`,
`dbo.TenantCreditPurchase_GetPage`); an expired grant counts for nothing, so there is nothing to repair on
one. It compares each page with the grants in one read (`dbo.TenantCreditGrants_GetBySources`) and makes
only the writes an event would have and the grant lacks: the grant, its revocation and its latest hold or
release. Each write is idempotent, so the reconcile and the events can meet in any order. Each repair is logged and
counted on `wbskt_management_credit_grants_repaired_total{change}`, which the `CreditGrantsRepaired`
alert watches.

**Staff grants.** Staff give credits from the platform admin (`POST /api/internal/admin/tenants/{tenantRef}/credit-grants`,
see `Docs/API.Endpoints.md`): at most 100,000 a grant, expiring within a year. The auth host writes
`TenantCreditsGrantedEvent` with source `staff` and the reference `{tenantRef}/{grantRef}`, where `grantRef` is the
staff change's idempotency key, to its outbox in the same transaction as the staff audit row; the main database records it as any other
grant. There is no purchase row behind it, so the reconcile above does not repair it: the outbox, written
in the change's transaction, is what makes it arrive. Revoking one (`…/credit-grants/{grantRef}/revoke`)
sends `TenantCreditGrantRevokedEvent` with source `staff` and a reference built from the tenant in the route,
so it can never name a bought pack or another tenant's grant. The expiry
email says the credits were added by Wbskt support rather than bought.

A grant whose payment has an open chargeback is **held** (`TenantCreditGrantHoldChangedEvent`,
`dbo.TenantCreditGrant_SetHold`): it stops counting towards the balance and is not drawn from while held,
and counts again once the chargeback is won or withdrawn. A lost chargeback revokes it as a refund does.
Each hold and release carries the purchase's `HoldRevision`, and the main database applies only a newer
one, so a hold delivered after its release changes nothing.

## Run history

A finished run, with its branches and history, is kept for the plan's `RunHistoryDays` (a tenant's
`runHistoryDays` override wins), counted from when it finished. A workspace with no copy of its
account yet loses no runs to its plan (only to the 365-day window below), and a downgrade keeps the old
plan's days for a while (see Downgrades below).
The engine's `HistoryRetentionGc` (hourly, leader only) hands every plan's days to
`dbo.Run_DeleteRetired`, which works out each workspace's cutoff and deletes the runs past it, posting
any credits they had not posted yet first. A run older than `HistoryRetentionWindowElevated` (365 days)
goes whatever the plan says. Run stats over a range longer than the plan keeps count only the runs
still kept; credit usage is read from the ledger, so it is not affected. A deleted workspace's copy
(`RetiredAt`) keeps no runs: its finished runs go at the next sweep, and `dbo.Workspace_Purge` then
removes its workflows.

## Messages

**The meter.** `dbo.ClientTraffic_InsertBatch`, which the event logger calls with each batch of client
traffic, also counts what it inserted into `dbo.WorkspaceMessageUsage` (per workspace per UTC day): a
client's message (`ClientMessageReceivedEvent`) is inbound, a command delivered to a client
(`ClientCommandDeliveredEvent`) outbound, and the plan's `MessagesPerMonth` counts both. It counts the
rows the insert wrote, in the same transaction, so the meter matches the traffic table and a redelivered
event adds nothing. The meter outlives the traffic's retention.

**The allowance.** The management host's `MessageAllowanceMonitor` (`MessageAllowanceWorker`, every
`Billing:MessageAllowanceInterval`, 1 minute) reads each account's month from the meter, pooled over the
tenant's workspaces (`dbo.WorkspaceMessageUsage_GetAccounts`), and compares it with the plan, overrides
included.

- **Free over its allowance is throttled**, not cut off: each of its clients may send one of its own
  messages a minute until the 1st. The monitor sends every socket host the whole list of throttled
  workspaces each time (`MessageThrottleSnapshot`, not an `IEvent`); the gateway's `MessageThrottle`
  holds it and lets each client one message a minute through, kept by client id so reconnecting
  does not earn a fresh one. `sys.*` messages
  (pongs, acks, OTA status) pass, so a throttled client stays connected and keeps answering. A list
  older than 5 minutes is ignored, so a management outage lets messages through rather than throttling
  an account that has since upgraded. The list is empty again on the 1st.
- **Maker, Pro and Team carry on past their allowance**, with no overage charge, so a customer never sees a
  surprise bill. Only at their plan's multiple of it (`Billing:PaidMessageThrottleMultiples`: 2 for Maker
  and Pro, 1.5 for Team) are they throttled the same way as Free, which stops one account loading the
  hosts without end. Team's is lower because one Team account at 2x (154 msg/s, about 5 GB of traffic
  rows) would fill the single VM's Express database by itself (#751). Each is a setting so pricing can
  move it; a plan left out keeps its default. Readings weigh on the database as much as traffic does: every number in a
  `state.report` is a `dbo.ClientReadings` row (about 45 bytes with its index, page compressed; an
  estimate from the schema, not yet measured on a staging copy). A Team account at its 1.5x throttle
  whose clients send one number per message is about 115 msg/s: 2 days of traffic rows (about 3.8 GB)
  plus 7 days of raw readings (about 70 M, 3.2 GB) is about 7 GB, near the 8 GB
  `DatabaseNearExpressLimit` alert. The readings scale with how many numbers each message carries, which no
  limit caps: the same account reporting five numbers a message would keep about 16 GB of readings alone.
  A Pro account at 2x keeps about 23 M raw readings (1 GB), a Maker one
  about 5 M (0.2 GB). That is why raw readings are kept 7 days on every paid self-serve plan, where Pro
  and Team once kept 30 (about 13 GB of readings for one Team account, #952); the hourly roll-up keeps
  charts exact for a year or two. With one Team account able to come near the limit alone, a second Pro
  or Team account is the point to move off SQL Express. The throttle notice is recorded under one key (200) for
  every plan, so a changed multiple never announces it twice. `PlatformMessageRateHigh` warns when the
  platform as a whole nears the single VM's 300 msg/s, whatever the plans.
- **Business is never throttled**; what it carries past the allowance is invoiced at $1 per million
  messages (see the overage report under Credits).
- Each account is told once per month and allowance, on the workspace that carried the most of it
  (`dbo.WorkspaceMessageLimit_Record` records it for each of the account's workspaces, so one added later does
  not raise it again; keyed by the share and the allowance, so a plan change within the month is told again against the new
  allowance; the email's period carries the allowance too): `WorkspaceMessageLimitApproachingEvent` at 80% (skipped when a check finds it already past
  100%), `WorkspaceMessageLimitReachedEvent` at 100% (`throttled` true on Free), and
  `WorkspaceMessagesThrottledEvent` when a paid plan reaches its throttle. The usage API reports
  `messages` with `throttled`. The auth host emails these (see Billing emails).

The throttle can trail the crossing by up to a minute plus the event logger's batching, so an account
can carry a little past where it is throttled. Commands sent from the console or the API are not refused: they
are counted when delivered.

## Readings

Every number a client reports in a `state.report` is a reading (`dbo.ClientReadings`), kept as sent for
the plan's `RawReadingsDays` and then as an hourly roll-up (`dbo.ClientReadingsHourly`: count, min, max
and sum per client, variable and hour of the client's time) for its `HourlyReadingsDays`. A tenant's
overrides of either apply. The management host's `ClientReadingRetentionService` (every
`Readings:RetentionInterval`, 1 hour) runs `dbo.ClientReadings_Compact` in batches:

- raw readings received before the plan's raw cutoff are deleted and added to their hour in the same
  transaction, so each reading is counted in exactly one table, and a reading arriving late for an hour
  already rolled up adds to it;
- hourly rows older than the plan's hourly cutoff are deleted;
- a deleted client's raw and hourly readings are cleared. `dbo.Client_Delete` queues the client
  (`dbo.DeletedClientReadings`) rather than deleting its history in its own transaction, and a report
  from a client deleted meanwhile is dropped.

Charts (`GET …/clients/{clientRef}/readings`) read both tables together, so a bucket's count, min, max and
average are exact across the boundary; a rolled-up hour lands whole in the bucket its start falls in.
CSV export reads raw readings only. Both tables and their indexes are page compressed. A workspace with
no account copy yet is skipped, so it loses nothing until its plan is known. Moving to a longer plan
keeps what is still there; nothing already rolled up comes back.

**Downgrades.** Retention sweeps cannot be undone, so a plan that lapses for a day must not cost a
customer their history. Each account copy carries its retention days, worked out from the catalogue
with the overrides applied (`WorkspaceAccounts.RawReadingsDays`, `HourlyReadingsDays`,
`RunHistoryDays`). When a copy moves to shorter retention, `dbo.WorkspaceAccount_Upsert` keeps the days
it had, or the longer hold still running from an earlier downgrade, in the `Held*` columns until
`RetentionHeldUntil`, `Billing:RetentionGraceDays` (30) later. Until then both sweeps keep the longer
of the two.

## Usage

Three reads show a plan against what has been used, all behind `billing.read` (every member's default):

- **The tenant's seats** on the auth host, `GET /api/v1/tenants/{tenantRef}/usage`: the plan, its limits
  and how many workspaces and members the tenant has, counted as `dbo.Workspace_Create` and the
  invitation procedures count them (`dbo.TenantSeats_GetBy_TenantId`).
- **Credits, messages, clients and runs** on the management host, `GET /api/v1/workspaces/{workspaceRef}/usage`:
  this month's use pooled across the tenant's workspaces (`dbo.TenantWorkspaces`, as the limits are
  checked), this workspace's share and cap, and its credits per day from the ledger
  (`dbo.WorkspaceUsage_GetSummary`, `dbo.WorkspaceCreditUsage_GetDaily`). `remaining` is what is left as
  `dbo.Run_Start` works it out (the plan's remainder, never below zero, plus `topUp`, less what runs have
  not posted and what the runs going still hold of their budgets), so the account refuses new runs once it reaches 0 (a workspace's own cap may refuse
  them sooner). `used`, `limit` and `topUp` alone do not add
  up to it once a pack has been drawn on: what the month posted past the allowance was taken out of
  `topUp` as it was posted, but stays in `used`.
  `topUpExpiresAt` and `topUpExpiring` say when the soonest-expiring credits bought run out and how many,
  and the workspace's `creditsReserved` is what its runs going still hold of their budgets, which
  `dbo.Run_Start` counts against the workspace's cap with what it has spent.
- **Each top-up** on the management host, `GET /api/v1/workspaces/{workspaceRef}/usage/top-ups`: the
  tenant's grants newest first (`dbo.TenantCreditGrants_GetByTenant`), each with what is left of it
  (`Credits − Drawn`), when it runs out, and a status that says why it can't be spent when it can't:
  refunded (`RevokedAt`), on hold over a chargeback (`HeldAt`), used up, or expired. The `remaining` of the
  active ones is `topUp` above, as `dbo.TenantCreditGrantBalance` counts it.

A refusal at a plan's limit (`PLAN_CLIENT_LIMIT_REACHED`, `PLAN_WORKSPACE_LIMIT_REACHED`,
`PLAN_MEMBER_LIMIT_REACHED`) carries the numbers behind it as Problem Details extensions: `plan`, `limit`
and `current`, read when the refusal is made. After a downgrade `current` can be past `limit`: clients
already registered keep working, and only new ones are refused, so "You have 140 clients; Maker allows
100" is the whole explanation.

A client refused for the plan's limit also raises `PlanClientLimitReachedEvent` (Warning, in the policy's
activity, and `OnPlanClientLimitReachedEvent { policyRefId, planCode, limit, current, clientRefId,
clientName, createdAtUtc }` on the workspace's console), so a board that registers and is refused leaves a
trace beyond its own log. A registration names the board (`clientName`, with an empty `clientRefId`); an
approval names the client, and a bulk approval raises it once for the first client it refused. A
registration raises it at most once an hour per policy, since a refused board keeps retrying.

The split follows where the data lives: seats are counted in the auth database, everything else in the
main one, and neither host calls the other to answer. Messages are on the management read, from the
message meter (see Messages).

## Payments

Money is taken by a payment provider on its own hosted pages; Dodo Payments is the first
(`DodoPaymentGateway`, behind `IPaymentGateway`). The auth host owns the plan, so payments live there.
Payments are off until the provider's API key and webhook signing secret are set
(`Billing__Dodo__ApiKey`, `Billing__Dodo__WebhookSecret`, or `DODO_PAYMENTS_API_KEY` and
`DODO_PAYMENTS_WEBHOOK_KEY`); the products sold are `Billing:Payments:Plans:{Plan}:{Interval}` and
`Billing:Payments:CreditPacks:{Name}:ProductId`. What each costs and adds is in code (`PlanPrices`,
`CreditPackPrices`), not configuration. The secrets come from the environment,
never from a file in the repository.

What is sold: Maker, Pro and Team, monthly and yearly (`DODO_PRODUCT_{MAKER,PRO,TEAM}_{MONTHLY,YEARLY}`),
and one credit pack, `Pack10k`: 10,000 credits for $5 (`DODO_PRODUCT_CREDITS_10K`), on every plan. At
$0.50 per 1,000 a pack costs more per credit than any plan (Maker gives 5,000 a dollar, Pro 6,250, Team
6,060), so a pack covers a spike and an upgrade covers growth. Business is invoiced, never checked out.

- **Buying.** `POST /api/v1/tenants/{tenantRef}/billing/checkout` (`billing.manage`) names a plan and
  interval or a credit pack, and answers the provider's checkout page. The checkout carries the tenant's
  reference in the provider's metadata (`tenant_ref`). Each tenant is its own customer with the
  provider: a tenant that has not paid yet checks out as a new customer, from the signed-in user's email
  and name (`always_create_new_customer`), never one the provider finds by that email; once it has paid,
  later checkouts attach the customer it paid as, whoever opens them
  (`dbo.TenantBillingCustomer_FindBy_TenantId`). Otherwise one person paying for two tenants would be
  one customer, and a billing admin of either would see and cancel the other's subscriptions in the
  portal. Two checkouts opened before the first is paid (a plan and a pack) make two customers; the
  portal opens the one with a live subscription.
  A tenant whose subscription is still billing changes its plan (below) or cancels it in the provider's
  portal (`POST …/billing/portal`) rather than starting a second one (409 `BILLING_SUBSCRIPTION_ACTIVE`).
  So does a subscription cancelled at the end of a period still paid for: a second one would bill for
  the same days, so the customer revokes the cancellation in the portal and changes plan, or checks out
  once it ends.
  A plan checkout stays open for `Billing:Payments:CheckoutReuseWindow` (30 minutes,
  `dbo.TenantCheckouts`): asking again for the same product in that time, from another tab or another
  admin, answers the same page rather than a second checkout that could be paid as well.
  Nothing changes until the provider confirms the payment.
- **A customer two tenants share.** Checkouts before each tenant had its own customer could make one
  person's tenants share one. Such a customer is never attached to a checkout again (the next one makes
  the tenant a customer of its own, which it keeps from then on). Its portal is refused to both tenants
  (409 `BILLING_CUSTOMER_SHARED`), and so is the portal of a tenant's own customer while its live
  subscription is still under a shared one, which that portal would not show. A warning is logged for
  each refusal and for a new subscription or credit pack the sync records under a shared customer. A
  provider customer cannot be split, so support separates them: it cancels the subscription at the end
  of its period from the provider's dashboard (or does what the tenant asks there), and the tenant checks
  out again once it ends, as a customer of its own. Deleting one of the two tenants removes its rows, and
  the other's portal opens again on a customer that still holds the deleted tenant's
  invoices. The tenants that share one are found with:

  ```sql
  SELECT Provider, CustomerId, COUNT(DISTINCT TenantId) AS Tenants
  FROM (SELECT Provider, CustomerId, TenantId FROM dbo.TenantSubscriptions
        UNION ALL
        SELECT Provider, CustomerId, TenantId FROM dbo.TenantCreditPurchases) c
  WHERE CustomerId <> N''
  GROUP BY Provider, CustomerId
  HAVING COUNT(DISTINCT TenantId) > 1;
  ```
- **Invoices.** `GET …/billing/invoices` lists the payments of the customer the portal opens
  (`dbo.TenantBillingCustomer_FindBy_TenantId`), newest first, read live from the provider a page at a
  time: the cursor is the provider's next page number and the moment the first page was read, which
  every later page reads up to, so a payment made meanwhile does not push a row onto the next page.
  Nothing is stored here; both routes share 30 calls a minute per tenant, so a page left reloading
  cannot spend the provider's rate limit that checkout and the sync need. A subscription payment
  carries the period it paid for (Dodo's `service_periods`); a credit pack carries the credits its
  recorded purchase bought. A status Dodo adds later is left out and logged. Checkouts never paid
  (waiting for a card, or abandoned) are left out, so a page can be shorter than asked while a cursor
  says more follow. Under a customer two tenants share, only payments whose metadata names the tenant
  are shown, which can hide a renewal that carries none. A tenant that never paid gets an empty page,
  with or without payments switched on. `GET …/billing/invoices/{paymentId}/pdf` reads the payment
  first and serves the provider's invoice only for a payment that went through under that same
  customer (and, under a shared one, names the tenant); any other id is 404
  `BILLING_INVOICE_NOT_FOUND`, so a guessed id of another customer's payment serves nothing. For now a
  tenant with two customers (two checkouts opened before the first was paid) sees only the payments of
  the one the portal opens.
- **Webhooks.** The provider posts to `/api/callbacks/billing/{provider}` (anonymous, unversioned, on
  api.DOMAIN and auth.DOMAIN). The Standard Webhooks signature over the raw body is checked first, with
  5 minutes' tolerance on its timestamp. Each event is stored once per provider and event id
  (`dbo.BillingWebhookEvents`) before it is acted on: a delivery of one already acted on is answered
  without acting again, and one that failed is acted on again when the provider redelivers it. An event
  only says which subscription or payment to read: `TenantBillingSync` reads it from the provider, so a
  late, repeated or reordered delivery cannot move a tenant to a plan it no longer pays for.
  That read happens while the provider waits for the answer, on purpose: the provider retries a
  delivery that fails or times out, and acting on it is idempotent, so a slow or failed read only
  costs a redelivery. Queuing the work instead would add a second store and a worker for no gain in
  what the tenant ends up on.
- **Changing plan.** `POST /api/v1/tenants/{tenantRef}/billing/plan` (`billing.manage`) with `{ plan,
  interval }` decides when the change takes effect, rather than the provider's defaults. An upgrade (a
  higher plan, or the same plan yearly instead of monthly) takes effect at once: the provider charges the
  prorated difference now (`prorated_immediately`) and leaves the plan as it was if that charge fails
  (`prevent_change`). Anything else is a downgrade, which the provider schedules for the end of the period
  paid for (`next_billing_date`), so the customer keeps what they paid for; until then the billing read
  shows it as the subscription's `scheduledPlan`, `scheduledInterval` and `scheduledAt` (stored from the
  provider's `scheduled_change`). An upgrade first drops a scheduled downgrade, which would otherwise
  undo it at the period's end, and asking for the plan already held drops it too. If the upgrade is then
  refused, the downgrade is scheduled again, so the customer does not renew on the plan they asked to leave. The subscription is
  read back at once, so the answer shows the change without waiting for the webhook. A subscription that
  is cancelled or behind on payment is changed in the portal instead (409
  `BILLING_SUBSCRIPTION_NOT_CHANGEABLE`); a tenant with none checks out (409 `BILLING_SUBSCRIPTION_REQUIRED`).
- **Subscriptions.** Every subscription as read is stored (`dbo.TenantSubscriptions`, keyed by provider
  and subscription id). The one that decides the plan (`SubscriptionPlan.Deciding`) is the oldest still
  billing that is not a duplicate, else the newest. Its status decides the plan (`SubscriptionPlan.Decide`): active, past due or on hold for under 7 days
  (`Billing:Payments:PastDueGrace`), or cancelled but inside the period paid for, keeps the paid plan;
  failed, expired, paused, past the grace period or past a cancelled period puts the tenant on Free; a
  pending one changes nothing. The plan moves through `ITenantPlanService.SetAsync`, so its overrides are
  kept and `TenantPlanChangedEvent` reaches the management host as for any plan change. An ended
  subscription's events do not replace a newer live one. Lapses with no webhook (a grace period running
  out, a cancelled period ending) are caught by `SubscriptionReviewWorker`, hourly, which reads each
  such subscription again before acting. The worker runs with payments off too, applying the stored
  copy, so an operator's plan still ends on time.
- **A second subscription paid for anyway** (two checkouts paid at once) is a duplicate: it is marked
  (`dbo.TenantSubscription_MarkDuplicate`), cancelled with the provider, and its payment refunded in full
  once (`dbo.TenantSubscription_ClaimDuplicateRefund`). A refund the provider certainly did not make
  (never reached, or refused with a 4xx other than 409 or 422) gives the claim back, so the next event
  asks again. Any other outcome (a timeout, a dropped connection, a 5xx, a 409 or 422 that may mean the
  payment is already refunded) may have gone through, so its claim is kept and it is never asked for
  twice: it is counted (`wbskt_auth_billing_refunds_total{outcome="unconfirmed"}`),
  `BillingRefundUnconfirmed` fires, the error log names the payment, and an operator checks it in the
  provider's dashboard and refunds by hand if needed (`DuplicateRefundClaimedAt` says when it was
  claimed). The refund call runs on the host's own token, so the provider hanging up on its webhook
  delivery does not cut it short. The tenant keeps the plan of its first subscription.
- **Chargebacks.** A payment whose dispute is open puts a credit pack on hold (see Credits); a lost
  dispute counts as a full refund, for a pack and for a subscription payment. A won or withdrawn dispute
  changes nothing.
- **Credit packs.** A one-time payment for a credit pack is recorded once per payment
  (`dbo.TenantCreditPurchases`), and the same transaction writes `TenantCreditsGrantedEvent` to the
  outbox; the grant is spendable for `Billing:Payments:CreditPackValidity` (365 days). A full refund
  writes `TenantCreditGrantRevokedEvent` once (see Top-ups under Credits).
- **Credit pack refunds** are a policy, not code (`Docs/Billing.Policies.md`): a pack is refundable in
  full within 14 days of purchase while none of its credits have been drawn (`Drawn` on its row in
  `dbo.TenantCreditGrants` is 0). An operator issues the refund in the provider's dashboard, and the full
  refund revokes the grant. Partial refunds are not offered: one would change nothing here, and the
  tenant would keep every credit of the pack.
- **Refunds of a subscription payment** withhold the paid plan until the subscription has been paid past
  the refunded period, a month or a year by the plan the payment's lines name, or by the subscription's
  own product when the payment carries none. A partial refund changes nothing.
- **Reading.** `GET /api/v1/tenants/{tenantRef}/billing` (`billing.read`) answers the plan, the
  subscription (status, period end, whether it ends there, when it fell past due) and what is on offer.
  Offers are empty while payments are off.

An operator sets a plan through `PUT /api/internal/tenants/{tenantRef}/plan`, optionally with `endsAt`.
It is recorded as an `Operator` plan and outranks any subscription until `endsAt` passes (never, without
one); `SubscriptionReviewWorker` then puts the tenant back on what its subscription pays for, clearing the
operator's limit overrides. This is how a Business plan is sold: the operator sets the plan, its
negotiated overrides and the contract's end date in one call. Each change is in every workspace's audit
log as `TenantPlanChangedEvent`, with the plan's source, end date and overrides.

A tenant moving to Business from a self-serve plan still has its subscription, which would go on charging
beside the contract. **Cancel it in the provider's dashboard first.** Putting an operator's plan on a tenant
with a subscription still billing is refused, 409 `PLAN_SUBSCRIPTION_BILLING` naming the subscription,
unless the request sets `keepSubscription` (as for a short staff plan given on top of what the tenant pays
for). Changing an operator's plan already on, its limits or its end, is not asked about again.

**Deleting an account** (`POST /api/auth/account/delete`) cancels, with the provider, every subscription
still billing of the tenants the account is the only member of, before anything is deleted, since those
tenants go with it. If the provider cannot be reached, or payments are off while such a subscription
exists, nothing is deleted: 503 `BILLING_SUBSCRIPTION_NOT_CANCELLED`, and the caller tries again.

**Operations.**
- `Billing:Dodo:Environment` must be `test_mode` or `live_mode`; anything else stops the host at start.
  Once started, `PaymentGatewayCheck` asks the provider whether it accepts the API key and logs a
  Critical line if not (usually a key for the other mode). It then reads every configured plan and pack
  product (`GET /products/{id}`) and logs a Critical line for each one whose price, currency (USD) or
  billing interval differs from the catalogue (`PlanPrices`, `CreditPackPrices`), that carries a
  discount or a free trial, lets the buyer choose the amount, charges metered usage, or that does not
  exist or cannot be read: a product id set to another plan's
  product, or a price changed in the dashboard, would otherwise let a customer pay one price for another
  plan's limits. The amounts are before tax. A plan or pack the catalogue has no price for is neither
  offered nor sold.
- Webhook outcomes are counted (`wbskt_auth_billing_webhooks_total{type,outcome}`: `done`, `set_aside`,
  `ignored` for an event that changes nothing a tenant has (`checkout_session.*`, `customer.*`,
  `abandoned_checkout.*`), `failed`, `signature_invalid`, and `signature_missing` for a request with no signature at all, such as
  a scanner). `BillingWebhooksSetAside` fires on any webhook set aside in an hour (a
  payment that may have reached no tenant), `BillingWebhooksFailing` on more than five failures in an
  hour, and `BillingWebhookSignaturesRefused` (critical) on more than two signatures that do not
  hold up in two hours: the provider stops redelivering after about a day, so a secret rotated on one side only has
  to be fixed before then, and the refused deliveries replayed from its dashboard.
- **Webhooks never delivered.** `BillingReconcileWorker` asks every hour, from the host's start, and
  the reconcile runs once every `Billing:Payments:ReconcileEvery` (a day) across every replica and
  restart (`dbo.BillingReconcile_Claim` keeps when it last started in `dbo.BillingReconciles`). It lists
  the provider's subscriptions and payments made in the last `Billing:Payments:ReconcileWindow` (3 days,
  longer than the provider's day of redeliveries), leaving out subscriptions never paid for (a checkout
  left open, `pending`), and reads each one again through `TenantBillingSync`, as a webhook would. It
  also reads the payment behind every refund made in that window and every dispute opened in the last
  `Billing:Payments:DisputeReconcileWindow` (120 days, as a dispute is won or lost weeks after it opens),
  so a refund or chargeback of an older payment whose webhook was lost still takes back the plan or the
  credits it paid for. A payment already read in the run is not read again. It pauses
  `ReconcilePause` (250 ms) between them for the provider's rate limit. A first payment whose webhooks
  all failed (paid, still on Free), a credit pack whose payment never arrived (no purchase row, so the
  hourly grant reconcile has nothing to repair) and a renewal's failed payment are all caught within a
  day. What was already handled grants, changes and sends nothing again: a plan already applied
  publishes no change, a pack already recorded is not granted twice, and a notice already sent is not
  sent again. It does rewrite the stored subscription's `UpdatedAt`, re-renders a payment-failed notice
  before its claim drops it, and asks the provider again to cancel a duplicate already cancelled. A
  subscription it stores first is stamped with the time of the reconcile, so if only a later duplicate's
  webhook arrived, the older provider subscription is the one marked duplicate and refunded.
  It counts each read on `wbskt_auth_billing_reconciles_total` (`kind`: `subscription`, `payment`,
  `refund`, `dispute`; `outcome`); a list the provider
  refused is `kind="<kind>_list", outcome="failed"` and one cut short at the 50-page cap (5,000 items)
  is `outcome="truncated"`; a provider timeout counts as failed. `BillingReconcileFailing` fires on any
  failed or truncated in a day; those are read again the next day while they are still in the window.
  A run stopped partway (the host shut down in a deploy) gives its claim back (`dbo.BillingReconcile_Release`),
  so the next hourly ask on any replica runs it again. A cut-short list may leave out the items nearest
  the end of the window if the provider lists newest first. A pending subscription is left out of the
  list, but a payment that names one still stores it, as that payment's webhook would. A cancellation of an older
  subscription is not in the list; the hourly review catches it once the subscription still reads
  `active` a day past its period.
- A subscription that still reads `active` a day after the period it paid for ended is read again from
  the provider by the hourly review, so a renewal or cancellation whose webhook never arrived is
  repaired. A first payment or a credit pack whose webhook never arrived is caught by the daily
  reconcile (above).
- The webhook endpoint has its own per-IP limit (`billing-webhooks`, 600 a minute), generous for a
  provider's retry burst; a refused delivery is redelivered.

## Billing emails

The auth host emails a tenant's billing admins (members with `billing.manage`, an active account and a
confirmed address) (`IBillingNotifier`). Each email names the number, the date and what to do next, and
links to `Billing:Payments:ReturnUrl` (the console's billing page). Each is sent once per kind and period:
`dbo.BillingNotice_Record` claims the notice in `dbo.BillingNotices` (tenant, kind, period) and queues its
emails in `dbo.BillingNoticeMails` in the same transaction, and only the first claim queues anything.
Nothing is claimed while no relay is configured or no one can be written to, so the notice goes out once
someone can receive it. The hosts that raise the events keep them too: the management host gives back a
message notice whose event the broker refused, so the next minute's check raises it again, and the
engine works out the credit notices owed from what the ledger holds against what was already announced
(`dbo.CreditNotices_GetDue`: `WorkspaceCreditCaps.NotifiedPercent` for the month in
`NotifiedMonthStart`, `TenantCreditMonths.NotifiedPercent`), and marks each threshold only once its event
is published. A notice the broker refuses, one owed when the engine stopped between a post and the
publish, and one reached only by credits `Run_DeleteRetired` posted are all found again: the poster
looks on the tick after one that could not publish everything, within a minute of a post that moved
credits (on a later tick if that one came too soon after the last look), and at least every 5 minutes; a
notice still refused after ten checks in a row is logged as an error. Raising a cap clears what was
announced against it, so the new cap's thresholds are announced as they are reached (the emails stay once
a month); a plan upgrade does not, as the allowance's emails would not go out again anyway. After the
deploy that added these columns, a notice already sent this month is published once more: the auth host
sends no second email, but the console shows the toast again and the audit log has one more row.

A month that is over is still looked at for its first 7 days (`CreditUsagePoster.LateNoticeWindow`): a
crossing posted in its last minutes, or owed across a broker outage over midnight on the 1st (#876). The
poster settles that month before it marks the new one, since a cap records only the last month it was told
about, and `CreditNotices_GetDue` counts a cap told about a later month as told about this one. Only
reaching 100% is announced late; an 80% warning has nothing left to warn of and is marked without one.
The month's spend no longer moves (credits are posted on the day they are posted), and it is read against
the limit as it stood: a cap changed since the month ended is left out, and an allowance is the one the
month's last post was drawn under (`TenantCreditMonths.Allowance`). The events carry the month
(`MonthStart`), and the auth host keys the email to it and words it in the past tense ("used all of its
workflow credits in October 2026", "its new runs were refused for the rest of October"). An event without
the month, sent before it was carried, means the month it was sent in. Not the in-memory mail queue sign-in mail uses: a billing notice is never asked
for again, so one lost there would never be sent. `BillingNoticeMailSender` (every minute) leases due
emails to one auth instance at a time and hands them to the relay; one refused is tried again after 1
minute, 5, 30, 2 hours and 12 hours, then given up and logged as an error. Sent ones are removed after 30
days.

| Kind | Raised by | Period |
|---|---|---|
| `CreditAllowance80`, `CreditAllowance100` | `TenantCreditAllowanceReachedEvent` (engine, `CreditUsagePoster`) | month |
| `CreditCap80`, `CreditCap100` | `WorkspaceCreditCapReachedEvent` | month and workspace |
| `Messages80`, `Messages100`, `MessagesThrottled` | the management host's message events | month (every workspace of the account reports; one email) |
| `PaymentFailed` | `TenantBillingSync`, on storing a past-due subscription | subscription and when it fell behind |
| `GraceEnding` | `BillingNoticeWorker` (hourly), when the grace ends within 2 days | as `PaymentFailed` |
| `Downgraded` | `TenantPlanChangedEvent` to a smaller plan, with the limits that drop and when history beyond the new retention goes (`Billing:RetentionGraceDays`) | plan revision |
| `PackExpiring` | `TenantCreditGrantExpiringEvent`: the management host's `CreditGrantExpiryWarning` (hourly, with the grant reconcile) claims each live grant with credits left that expires within 30 days once (`dbo.TenantCreditGrants_ClaimExpiring`) and names what it has left; a spent grant is never announced | grant |

Upgrades are not emailed: the admin made them and sees them.

Lock order, where a procedure takes more than one: the trigger key lock, then the test-run lock, then the
plan lock, then the workspace's cap lock, then the root run's counter row (`dbo.Run_Start`); the run
counters, then `dbo.WorkspaceCreditUsage`, then the tenant's grants and `dbo.TenantCreditMonths`
(`dbo.RunCredits_Post`, `dbo.Run_DeleteRetired`); the clients' and policies' rows, then the plan lock (client procedures).
