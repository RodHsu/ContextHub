# Dashboard functional acceptance

Treat release health, browser layout, functional behavior, and authenticated readback as separate checks. A healthy deployment or a route returning HTTP 200 is not approval of an interface.

## Entry points and functional intent

| Surface | Primary location | Keep and verify |
| --- | --- | --- |
| Memory retention | Background jobs | Candidate filtering, draft decisions, policy preview and review-plan export |
| Data sources | Operations | Source configuration, synchronization and event history |
| Connectivity | Agent executions | Recent status/latency observations; retain existing observation bounds |
| Governance checks | Governance recommendations | Analysis, findings and exception dispositions |
| Evaluation | Governance recommendations | Run suites and inspect evaluation evidence |

These links can also be found in command search by an authorized administrator. Removing a repeated menu link does not disable a route, schedule, authorization check, or API. Direct-route access control is intentionally unchanged.

## Isolated proof

- `Dashboard_route_inventory`: enumerate compiled Razor routes, including disabled features and access-denied outcomes; check both account classes, both interface languages, CSS widths 320/375/768/1024/1440, no whole-document or main-area horizontal overflow, and no visible broken images. Write per-viewport JSON and screenshots for failed samples.
- `Work_items_500`: use explicit isolated fixtures for five pages of 100 items in one project and 500 results across five projects. Cover first/last items, cross-page search, status filtering, selecting and reading a long detail, and returning to the narrow-screen list without losing search state.
- `Sources_500_backing_records`: keep the 500 source cards inside a keyboard-scrollable list and verify editing by reading back the last card, without running a real sync.
- `Logs_500_backing_records`: verify the recent-results cap and use search to reach an older record. Record the difference between backing count, cap and searchable scope.

Run the appropriate browser tests against the exact candidate and a compatible Chromium executable:

```sh
dotnet test tests/Memory.DashboardTests/Memory.DashboardTests.csproj \
  --filter 'FullyQualifiedName~Dashboard_route_inventory|FullyQualifiedName~Work_items_500|FullyQualifiedName~Logs_500_backing_records|FullyQualifiedName~Sources_500_backing_records'
dotnet format ContextHub.slnx --verify-no-changes
```

The browser harness serves the dashboard in its isolated testing environment. Its synthetic API responses are not proof that an external provider works or that production writes persist. Record exact source revision and fixture, route/role/language/width, observed outcomes, failed/skipped cases, and whether screenshots were reviewed.

## Completion boundary

Before calling the milestone complete, exercise every retained workflow through authenticated operation and independent readback on the isolated candidate, including failures and empty states. Use at least 500 realistic synthetic rows behind each pertinent list unless the domain has a deliberate bounded diagnostic window; for a bounded window record why it exists and what a user can retrieve through other controls. Test supported keyboard/focus behavior and actual browser 200% zoom, separately from narrow CSS widths. Do not seed production or remove the backend of a hidden entry. Release and any production acceptance are separately approved and recorded.
