# SME Platform

One repository, one .NET project per service. Services build and run separately, and share local infrastructure through Docker Compose.

This started as the repository skeleton (UC-001). The first product behavior is tenant registration in Identity (UC-006); sign-in, billing and the rest are not implemented yet.

## Layout

```
src/BuildingBlocks     Shared library. Cross-cutting types only.
src/Gateway            HTTP entry point (port 5080)
src/Identity           Tenants, branches, users, and roles (port 5081)
src/Notifications      Outbound messages, including later OTP delivery (port 5082)
src/Audit              Audit trail (port 5083)
src/Billing            Billing (port 5084)
src/Templates          Sector templates (port 5085)
tests/<Service>        Empty xUnit project for that service
```

A service project does not reference another service project. Shared code goes in `src/BuildingBlocks`, and `Sme.BuildingBlocks` does not reference a service.

`Directory.Build.props` pins the target framework (`net10.0`) and turns on nullable reference types. `Directory.Packages.props` holds test package versions. `Sme.Platform.slnx` is the solution.

## Prerequisites

- [.NET SDK 10](https://dotnet.microsoft.com/download) (LTS). `global.json` accepts any 10.0 SDK.
- Docker with Compose v2.

## Build and test

```bash
dotnet build Sme.Platform.slnx
dotnet test Sme.Platform.slnx
```

Identity tests (UC-006) need the local Postgres, because they prove row-level security in the database itself:

```bash
docker compose up -d --wait
dotnet test Sme.Platform.slnx
```

The other `tests/<Service>` projects are intentionally empty until a later card adds behavior.

## Identity: tenants (UC-006)

- `POST /tenants` with `{ "name": "..." }` registers a business and returns its id.
- `GET /tenants/{id}` with the `X-Tenant-Id` header returns the tenant only when it is the caller's own; any other id is `404`.
- Data lives in the `identity` schema (one schema per service). `identity.tenants` has row-level security: each request runs in a transaction as the unprivileged `identity_app` role with `app.tenant_id` set, so the database hides and refuses other tenants' rows.
- `X-Tenant-Id` is a stand-in until sign-in (UC-007) puts the tenant in a verified token and the Gateway (UC-011) becomes the only caller. It is not authentication; do not expose Identity publicly.
- In Development the service creates its schema on startup (`Database:MigrateOnStartup`) using the Compose defaults in `appsettings.Development.json`. Other environments set `ConnectionStrings__Postgres` and run migrations as a separate step (UC-013).

## Identity: branches (UC-008)

- `POST /branches` with `{ "name": "...", "hours": { "sun": [{ "open": "09:00", "close": "18:00" }] } }` adds a location to the caller's tenant. Days are `mon` to `sun`, times are local `HH:mm`, and a day that is missing or empty is closed. A day may have several intervals that do not overlap. An interval cannot pass midnight.
- `GET /branches` lists the caller's branches; `GET /branches/{id}` reads one. Another tenant's branch is `404`.
- A branch name is unique within its tenant (`409`). `identity.branches` has the same forced row-level security as tenants.
- The tenant comes from the `X-Tenant-Id` header, as above.

## CI

GitHub Actions runs on every pull request and every push to `main`. The job is named **Build and test**. It restores, builds, and tests `Sme.Platform.slnx` with the .NET SDK from `global.json`, checks `docker compose config`, starts Postgres with `docker compose up -d --wait`, then runs `docker compose down -v`. The job is limited to 8 minutes.

A pull request whose tests fail cannot be merged once the repository owner has required the **Build and test** check on the target branch. That setting is documented in `docs/branch-protection-for-owner.md` and is applied by the owner, not by this change.

## Run Postgres

Compose starts Postgres only. The defaults below are local placeholders, already applied when `.env` is absent, so a clean machine does not need extra setup:

| Variable | Default |
| --- | --- |
| `POSTGRES_USER` | `sme` |
| `POSTGRES_PASSWORD` | `change-me` |
| `POSTGRES_DB` | `sme_platform` |
| `POSTGRES_PORT` | `5432` |

```bash
docker compose up -d
docker compose ps
```

Copy `.env.example` to `.env` only to override those values. Do not commit `.env`. Do not reuse `change-me` anywhere except this local database.

Postgres 18 keeps its data files under `/var/lib/postgresql/18/docker`. The Compose volume is mounted at `/var/lib/postgresql`.

Stop it with `docker compose down`. Add `-v` to drop the data volume.

## Run a service

```bash
dotnet run --project src/Identity
```

`GET http://localhost:5081/health` returns the service name. The ports are listed in the layout above and in each project's `Properties/launchSettings.json`. Services do not connect to Postgres yet.

## Architecture

`docs/architecture.md` describes the services, boundaries, request and event flow, tenancy and environments, and maps every card to its section. Decisions are ADRs under `docs/adr/`. Read both before implementing a card.

## Not in this skeleton

- Architecture docs and ADRs (UC-003)
- Product behavior beyond tenant registration: phone OTP, the gateway auth check, the outbox, App Insights
- Product behavior: tenants, row-level security, phone OTP, the gateway auth check, the outbox, App Insights
- Container images for the .NET services
- The web and mobile clients (UC-018, UC-019)

## Decisions

- **.NET 10 (`net10.0`).** Latest LTS at the time of the skeleton. .NET 8 is out of support.
- **Solution format is `slnx`.** That is what `dotnet new sln` writes on the .NET 10 SDK.
- **xUnit** for test projects, with versions centralized in `Directory.Packages.props`.
- **One local Postgres 18 instance and one database.** No schemas or roles yet. Services are not containerized; Compose is the shared database, and `dotnet run` starts a service.
- **Platform is not an HTTP service.** Gateway, Identity, Notifications, Audit, Billing, and Templates are the service projects. Platform cross-cutting code belongs in `Sme.BuildingBlocks`.
- **HTTP only on localhost.** Dev HTTPS certificates are not required for the skeleton.

## Open decisions

These need the owner before later cards lock them in. They are recorded as **Proposed** ADRs:

- The repository license — `docs/adr/0009-repository-license.md`.

Still open without an ADR, to be decided on the card that needs it:

- Whether each service gets its own image in Compose before the Azure staging environment (UC-013).
- Whether the classic `.sln` format is required for a tool that cannot read `slnx` (see ADR-0001).
