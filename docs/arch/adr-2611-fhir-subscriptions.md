# ADR-2611: FHIR Topic-Based Subscriptions

**Status**: Proposed
**Date**: 2026-11-30
**Feature**: FHIR Subscriptions and notifications

## Summary

Add standard FHIR subscriptions, so that clients are notified when resources change. The first release targets R4 with the [Subscriptions R5 Backport IG](https://hl7.org/fhir/uv/subscriptions-backport/), plus R4B and R5, on SQL Server only. It is off by default. A background worker reads committed changes from the existing SQL transaction log, matches them in memory, and sends notifications through a delivery channel. The write path does not change.

Receivers get only matching changes, in order, in the standard FHIR format. v1 delivers to webhooks; a managed-identity queue channel is the planned next step (option G). A working prototype exists on [`marrobi/fhir-server` `feature/fhir-subscriptions`](https://github.com/marrobi/fhir-server/tree/feature/fhir-subscriptions). The [design proposal](Proposals/fhir-subscriptions-design.md) has the full scope, design and release gate.

## Decisions requested

The product group (PG) and maintainers must settle these before this ADR is accepted. Each one has a recommended answer.

| # | Decision | Recommendation | If we choose differently |
|---|---|---|---|
| 1 | Which change source the worker reads (options A4 and A2) | `Transactions` | `ResourceChangeData` adds a write to every resource write, takes a table lock on reads, and depends on change capture retention. |
| 2 | Whether v1 ships both change sources | `Transactions` only. Add the change feed later if needed. | About 330 feature and 160 test lines more, a second test matrix, and a setting that cannot change after first use. |
| 3 | How the code is delivered (option group D) | D2: a series of PRs into `main`, each off by default | See [PR phasing](#d-pr-phasing). |
| 4 | Whether historical versions loaded by `$import` notify (`NotifyHistoricalVersions`) | No (`false`) | `true` can send a burst of notifications about old changes. |
| 5 | Whether topics are allowed on types that keep no history (`UnversionedResourceTypes`) | Allow, with documented gaps (`AllowWithGaps`) | `RequireHistory` is safer but less useful. |
| 6 | Whether subscriptions expire (`MaxLifetimeDays`) | Never (`0`) | A limit switches subscriptions `off` and limits stale access, but a client that never renews stops receiving notifications without noticing. For clinical work that is the worse failure. |
| 7 | How webhook credentials in headers are handled (option group C) | C1 for v1 | See [webhook credentials](#c-webhook-credentials). |
| 8 | Whether to block deleting a topic that active subscriptions use | Block | Deleting stops those subscriptions without warning. |
| 9 | Confirm that Azure Health Data Services events read `ResourceChangeData` | Owner: managed service team | If not, re-check [proposal section 9](Proposals/fhir-subscriptions-design.md#9-impact-on-azure-health-data-services-events). |
| 10 | What happens when a webhook stays unreachable (`MaxErrorHours`) | Never switch it off (`0`). Keep it in `error` with its waiting events, and keep checking (decision 11). | A limit caps database growth, but a long outage then loses notifications without the client noticing. |
| 11 | How a subscription recovers from `error` (option group E) | E2: the server recovers on its own | See [recovery from error](#e-recovery-from-error). |
| 12 | Whether topic edits change what existing subscriptions receive (option group F) | F1: yes, limited by each grant, and documented | See [topic changes](#f-topic-changes-and-existing-subscriptions). |
| 13 | Which delivery channels v1 ships (option group G) | G2: webhooks only, with a channel contract that can be extended | See [delivery channels](#g-delivery-channels). |
| 14 | Azure Health Data Services: sending to private endpoints, and capturing Azure RBAC roles in the grant (the grant reads roles from the token) | Owner: managed service team | Without both, the managed service can only send to public endpoints, and grants may not reflect the caller's roles. |

## Context

Customers want to know when FHIR data changes without polling. FHIR defines this as [topic-based subscriptions](https://hl7.org/fhir/R5/subscriptions.html). A *topic* says what kind of change matters. A *subscription* is a client's request for notifications on one topic, with filters and an endpoint. The managed Azure Health Data Services FHIR service runs R4, so **R4 with the Backport IG is the main target**. R4 has no `SubscriptionTopic` resource type, but clients must still be able to define topics through the API.

The FHIR minimum is:

- `Subscription` read and write
- `SubscriptionTopic` read and search on R4B and R5
- The `$status` operation
- One channel type and one payload type

For rest-hook, the client endpoint must accept a handshake before the subscription becomes `active`.

The SQL data store already records every write in `dbo.Transactions`. A *visibility watermark* marks the point below which all transactions have finished. Transaction IDs are assigned when a transaction starts, from the SQL Server clock.

Constraints:

- **Writes are not slowed down.** Matching and sending happen in the background. With the feature off, behaviour does not change.
- **Existing events are not changed.** The `ResourceChangeData` change feed, which is presumed to feed [Azure Health Data Services events](https://learn.microsoft.com/azure/healthcare-apis/events/events-overview), is not modified. Reading it is allowed.
- **All write paths are covered.** This includes REST, bundles, `$import` and bulk operations. Each match gets exactly one event number, including after a crash and restart. Sending is best-effort.
- **Access is respected.** Notifications respect the access of the identity that created the subscription (its grant), even without an HTTP request. Checks *fail closed*: if access cannot be confirmed, nothing is sent ([ADR-2609](adr-2609-smart-authorization-fail-closed.md)). Background work uses caller-owned service scopes ([ADR-2610](adr-2610-caller-owned-scopes.md)).

Today, Azure Health Data Services customers use [FHIR events](https://learn.microsoft.com/azure/healthcare-apis/events/events-overview). An event gives only the resource type, ID and version, with no FHIR filtering and no ordering. To get topic-style notifications, the customer must read and match every change in their own service. This feature does the matching in the server.

Webhooks are weak for delivering straight to third parties: credentials are stored in the resource (option C), and a hosted service can only reach public endpoints. A safer layout is server → the customer's own service or queue → subscribers.

Three earlier attempts were closed without public review: #4474, #4628 and #5478. Each was a large, multi-layer PR with no agreed design. [Appendix A of the proposal](Proposals/fhir-subscriptions-design.md#appendix-a-lessons-from-earlier-attempts) records what is known about them.

## Options Considered

### A. Where changes come from, and how they are matched

| # | Option | Result |
|---|---|---|
| A1 | Match inside the API request pipeline | **Rejected.** It runs before commit, `$import` and bulk jobs bypass it, and it slows every write. |
| A2 | Read the `ResourceChangeData` change feed | **Viable alternative.** It records create, update and soft delete. However, it is off by default and its reader takes a table lock (`TABLOCK, HOLDLOCK`) that can block writes. Its retention is managed outside this repository, and it does not record imported history. |
| A3 | Queue one job per committed transaction (an earlier prototype) | **Rejected.** It adds one job per write and needs coordination to keep one cursor across workers. It also read only current rows, so it lost versions after rapid updates. |
| A4 | One background worker reads `dbo.Transactions` from a saved position (the *cursor*) and matches in memory | **Chosen.** It is always on and adds nothing to writes. Results and the cursor are saved together, so a restart cannot create duplicates. One long transaction delays every subscription, and exact matching needs resource history. |
| A5 | Evaluate criteria with database queries (chained parameters, `_has`, terminology) | **Rejected.** It needs one query per change per subscription. These criteria are rejected when a topic or subscription is written. |
| A6 | Match in a separate service that consumes Azure Health Data Services events through Event Grid | **Not chosen**, but it is what customers build today. It works only for the managed service, needs extra Azure resources, reads every changed resource, and cannot support `$status` or manage subscription status without a gateway. Details are in [proposal section 6.2](Proposals/fhir-subscriptions-design.md#62-change-source-options). |

### B. How R4 clients define topics

| # | Option | Result |
|---|---|---|
| B1 | Also support classic R4 subscriptions, where `criteria` is a search URL | **Rejected.** Topic-based subscriptions replace this model. Supporting both doubles the validation rules and notification formats. |
| B2 | Store R4 topics as `Basic` resources with code `fhir-types#SubscriptionTopic`, with topic elements carried as extensions under a published profile | **Chosen.** Topics stay valid R4 resources and reuse REST, search, history and authorization. The layout follows HAPI FHIR. |
| B3 | Add a non-standard `/SubscriptionTopic` endpoint to R4, or allow only server-configured topics | **Rejected.** The endpoint is not R4 standard, and configured-only topics do not meet the requirement to define topics through the API. |

### C. Webhook credentials

A subscription can carry HTTP headers that the server sends with every notification (`parameter` on R5, `channel.header` on R4 and R4B), for example a bearer token or an API key. The spec requires the server to send them, but says `Subscription` is not secure storage for secrets. In the prototype, values are plain text, visible to anyone with `Read` on `Subscription` and in `$export`, and never logged. The same applies to secrets in endpoint URLs.

| # | Option | For | Against |
|---|---|---|---|
| C1 | **Allow headers, and document that they are not secure storage.** Advise a limited-use, revocable value per subscription. | Matches the spec. No extra work. | Relies on guidance. Values are visible to readers and in exports. |
| C2 | **As C1, plus hide values** from callers without `Write` on `Subscription` | Fewer people see the values | Non-standard. Read-edit-write and export round trips lose the values. |
| C3 | **Store values in a secret store**, such as Key Vault, with a reference in the resource | Real secret storage | Larger design, not in the spec, and a new dependency. |
| C4 | **Do not accept credential headers.** The server proves its identity: a signature (HMAC or JWT), a managed-identity token, or mutual TLS. | No customer secret stored | Non-standard for rest-hook. Existing webhooks need changes. |

**Recommended: C1 for v1.** C2 and C4 follow once customer needs are known. A managed-identity token is the smallest useful C4 step: a relay can check it and add OAuth or mutual TLS for the final receiver ([proposal section 6.6](Proposals/fhir-subscriptions-design.md#66-delivery-channels-and-deployment)).

### D. PR phasing

The prototype has about 11,000 lines of feature code and 6,700 lines of tests, in about 190 files. That is about three times the size of #4628, which never got a review.

| # | Option | For | Against |
|---|---|---|---|
| D1 | **One feature PR**, off by default | One review covers the whole design. | Too large to review. The same pattern stalled #4474 and #4628. |
| D2 | **A series of PRs into `main`**, each off by default with its own tests | Each PR is at most about 4,000 feature lines, reviewed by the right owners. | `main` holds an incomplete, unadvertised feature until the last PR. The schema ships unused from PR 4. |
| D3 | **Feature branch**, with reviewed PRs into it and one final merge | `main` is untouched until the feature is done. | The final merge is still the whole feature. The branch drifts, and schema versions can clash. |
| D4 | **Thin end-to-end slice first** (R4 Backport, `Transactions`, `id-only`, rest-hook, `$status`) | Customer value and measurements come earliest. | The first PR still crosses every layer (7,000–8,000 lines). |

**Recommended: D2**, with D4's narrower first scope where it is cheap. Defer the `ResourceChangeData` source (decision 2). Five PRs: permission and settings; evaluator; models, converters, validation and grants; SQL and matching; delivery, `$status` and E2E tests. Sizes and reviewers are in [proposal section 8.1](Proposals/fhir-subscriptions-design.md#81-pr-phasing). Until PR 5 merges, `Subscriptions:Enabled=true` is unsupported and subscriptions are not advertised.

### E. Recovery from error

A rest-hook subscription becomes `active` after a successful handshake. The spec says to set `error` when notifications fail and `active` when one succeeds, but not whether the server should try again while in `error`. Without that, one failed handshake or a 30-second outage stops notifications until someone resets the subscription. For clinical work, that is a safety hazard.

| # | Option | For | Against |
|---|---|---|---|
| E1 | **Manual only.** In `error`, nothing happens until the client or an administrator sets `requested`. | Simplest. The spec's minimum. | A short outage stops notifications until someone notices. |
| E2 | **Server recovers on its own.** Handshakes, heartbeats and notifications share one retry policy. In `error`, the server sends recovery handshakes with growing gaps, up to every 15 minutes. | Recovers without anyone acting. Same in every deployment. | Keeps contacting endpoints that are gone for good, at most 96 times a day each, until switched `off`. |
| E3 | **Operator reset job** outside the server | No server change | Every deployment must run it. Each reset writes a new version and restarts the `MaxErrorHours` clock. |

**Recommended: E2.** On recovery, waiting events are sent in order with their original numbers. Changes before the first successful handshake are not notified; clients run a catch-up search. Detailed behaviour and the alerts are in [proposal section 6.7](Proposals/fhir-subscriptions-design.md#67-recovery-from-error).

### F. Topic changes and existing subscriptions

A subscription's grant covers its topic's URL, not the topic's content. When a topic author widens a topic, every subscription on it receives the new changes at once, possibly at an endpoint that belongs to someone else. Grants still apply. See [proposal section 6.8](Proposals/fhir-subscriptions-design.md#68-topic-changes).

| # | Option | For | Against |
|---|---|---|---|
| F1 | **Apply edits straight away, and document it.** Publish wider topics as a new topic or version. Creators who need a fixed scope name a versioned canonical. | Matches the spec. Fixes reach every subscriber. No extra work. | A subscription's scope can widen without its creator acting. |
| F2 | **Bind the grant to the topic's trigger types** when it is captured | A topic edit cannot add resource types to existing subscriptions. | Criteria changes within a type still apply. Added types silently do nothing until each creator renews. |
| F3 | **Re-check grants when topics change**, and set `error` if a grant cannot read a new type | Surfaces creators who cannot read the new types | Does not stop new types reaching the endpoint when the creator can read them. One edit can stop many subscriptions. |

**Recommended: F1 for v1.** Topic authors are trusted administrators, and every event is still checked against the grant. Revisit F2 if less-trusted parties author topics.

### G. Delivery channels

v1 ships webhooks (`rest-hook`). Webhooks store credentials in the resource, can reach only public endpoints from a hosted service, and have no dead-letter queue. An Azure Service Bus channel would send the same notification bundle using the server's managed identity, with no stored secret, ordered sessions and a dead-letter queue. Today the channel contract is tied to webhooks: every channel gets the `https` endpoint and header checks, and a channel receives only the payload text.

| # | Option | For | Against |
|---|---|---|---|
| G1 | Webhooks only. Keep the channel contract as it is. | Smallest v1 | Adding a channel later changes a public interface. |
| G2 | Webhooks only, but each channel validates its own endpoint, and channels also receive the notification type and event numbers. Service Bus follows in its own PR and project. | Same v1 size. The next channel needs no breaking change. | Small interface change in v1. |
| G3 | Webhooks and Service Bus in v1 | Managed-identity delivery from the start | Adds the Azure SDK, emulator tests and settings to v1. |

**Recommended: G2.** Choose G3 if the managed service's first customers need it.

## Proposed decision

Accepting this ADR means agreeing to build FHIR topic-based subscriptions as follows. Answers to the [decisions requested](#decisions-requested) may change individual rows.

| Question | Choice | Why |
|---|---|---|
| What do we build? | Topic-based subscriptions for R4 (Backport IG), R4B and R5 on SQL Server, behind `FhirServer:Subscriptions:Enabled` (default `false`) | Standard FHIR, and R4 is the managed service's version. Off by default, so nothing changes for existing customers. |
| How are changes detected and matched? (A) | **A4:** one background worker reads `dbo.Transactions` and matches in memory | Adds nothing to writes and covers every write path. |
| How do R4 clients define topics? (B) | **B2:** `Basic` resources with a published profile | Valid R4, and compatible with HAPI FHIR. |
| How are webhook credentials handled? (C) | **C1:** allow headers, and document that they are not secure storage | Matches the spec. Stronger options can follow. |
| How is the code delivered? (D) | **D2:** five PRs into `main`, each off by default | Each PR is small enough to review. |
| How does a subscription recover from `error`? (E) | **E2:** the server retries handshakes and heartbeats, keeps checking an endpoint in `error`, and never switches it `off` by default | Outages end without anyone acting, and no notifications are discarded. Metrics make stuck subscriptions and backlogs visible. |
| Do topic edits reach existing subscriptions? (F) | **F1:** yes, limited by each subscription's grant, and documented | Topics are shared and curated by trusted administrators. Per-event authorization still applies. |
| Which delivery channels ship? (G) | **G2:** webhooks in v1, with a channel contract that can be extended. A Service Bus channel follows. | Keeps v1 small. The next channel needs no breaking change. |

The v1 scope is in [proposal section 3](Proposals/fhir-subscriptions-design.md#3-feature-support-matrix), and the design in [proposal section 6](Proposals/fhir-subscriptions-design.md#6-implementation-design).

## Consequences

### Benefits

- Standard FHIR clients, starting with R4 Backport clients, get filtered notifications in event-number order and can detect numbered gaps.
- Customers do not need their own matcher over the events feed.
- Write performance and existing Azure Health Data Services events do not change.
- The in-memory evaluator depends only on Core abstractions. Other features, or an external service (option A6), can reuse it.
- Under D2, each PR is small enough for the owning team to review.

### Costs and limits

- **New components:** two SQL tables, the event worker, the delivery service, the evaluator, version converters and one data action (`DataActions.All` grows). A new schema version ships with PR 4.
- **Delay:** one long `$import` or stuck transaction delays every subscription.
- **Throughput:** one worker limits matching speed. The fallback is to split work by resource type.
- **Missed changes:** history cleaned up before the worker reads it, or a backwards SQL clock step, can skip a change with no numbered gap. Changes before the first successful handshake are not notified. See [proposal section 6.3](Proposals/fhir-subscriptions-design.md#63-design-decisions).
- **Access:** the grant cannot see access removed in the identity provider, and subscriptions never expire by default. Delivery checks current server roles, and administrators can switch subscriptions `off`.
- **The creator's grant governs delivery**, even when the endpoint belongs to someone else. For service identities without SMART scopes it passes every event or none, and topic filters are not a security boundary. A service that creates subscriptions for third parties must enforce each party's access itself ([proposal sections 3.7 and 6.6](Proposals/fhir-subscriptions-design.md#66-delivery-channels-and-deployment)).
- **Webhooks:** credentials are stored in the resource, there is no dead-letter queue, and a failed event holds back later ones. An unreachable webhook leaves a growing backlog until it is switched `off`.
- **R4 topics are a server extension.** Interoperability with HAPI FHIR 8.12.0 was checked; other servers are not guaranteed.

### Follow-ups

- The PG and maintainers resolve the decisions requested above.
- The release gate requires measured throughput, database load and notification delay, plus a latency target ([proposal section 7](Proposals/fhir-subscriptions-design.md#7-v1-release-gate)).
- A tracking issue, an owner and named reviewers are needed for each PR in the chosen phasing option.
- The clinical-safety hazard log records unreachable webhooks and the gap before activation, with the alerts in option E as controls.
- A follow-up ADR covers the Service Bus channel (option G).
- The user guide describes the trusted-service layout for third-party subscribers.
- No existing ADR becomes obsolete. The subscription registry reuses the cache-sync pattern from [ADR-2603](adr-2603-load-independent-search-param-cache-sync.md).
