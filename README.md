# cash-bridge

CashBridge is an infrastructure platform that enables financial transactions between external banks and digital wallets, and physical devices such as ATMs, cash deposit machines, kiosks, and terminals.

It is a demonstration project: every bank, wallet, and device is simulated, and no real money is involved.

## Build and test

Requires the .NET 10 SDK. Integration tests also need a running Docker engine, because they start PostgreSQL in a container.

```bash
dotnet build
dotnet test
dotnet test --filter "Category!=Integration"   # without Docker
```

## Run

Requires Docker with Compose v2. Everything in containers:

```bash
cp .env.example .env        # then set your own passwords
docker compose --profile full up --build
```

For development, start only PostgreSQL and the Aspire Dashboard (http://localhost:18888), and run the applications from the IDE or the command line. An application cannot run both ways at the same time, because the addresses are the same.

```bash
docker compose up -d --wait
dotnet user-secrets set "ConnectionStrings:CashBridge" "Host=localhost;Database=cashbridge;Username=cashbridge;Password=<APP_DB_PASSWORD>" --project src/CashBridge.Api
```

| Application | Command | Address |
|---|---|---|
| API | `dotnet run --project src/CashBridge.Api` | http://localhost:5100 |
| BackOffice | `dotnet run --project src/CashBridge.BackOffice` | http://localhost:5200 |
| Provider simulator | `dotnet run --project simulators/CashBridge.Simulators.Provider` | http://localhost:5300 |
| Device simulator | `dotnet run --project simulators/CashBridge.Simulators.Device` | http://localhost:5400 |

Every commit on `main` that passes the vulnerability scan is also published as four container images, tagged with the full commit SHA:

```bash
docker run --rm -p 127.0.0.1:5100:8080 ghcr.io/hugenota/cash-bridge/api:<commit SHA>
```

Each application exposes `/health/live` and `/health/ready`.

The API needs its database: it applies migrations at startup and stops with an error when the database is missing.

## Database migrations

Every module has its own schema and its own migrations. After changing the model of a module, create a migration:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Modules/CashBridge.Transactions --startup-project src/CashBridge.Api --context TransactionsDbContext
```

Then change the generated class from `public` to `internal`, because only `Contracts` may be public. The architecture tests check it.

## Structure

The API is a modular monolith. Each project in `src/Modules` keeps its types `internal` and exposes only its `Contracts` namespace and one registration class. Simulators and the BackOffice talk to the API over HTTP and never reference a module. `tests/CashBridge.ArchitectureTests` enforces these rules.
