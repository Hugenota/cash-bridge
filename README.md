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

The provider simulator needs its own database and the credentials shared with the API:

```bash
dotnet user-secrets set "Providers:019b6a00-0000-7000-8000-00000000000a:Adapter" "DemoBank" --project src/CashBridge.Api
dotnet user-secrets set "Providers:019b6a00-0000-7000-8000-00000000000a:BaseAddress" "http://localhost:5300" --project src/CashBridge.Api
dotnet user-secrets set "Providers:019b6a00-0000-7000-8000-00000000000a:ApiKey" "<DEMO_BANK_API_KEY>" --project src/CashBridge.Api
dotnet user-secrets set "ConnectionStrings:Bank" "Host=localhost;Database=provider_simulator;Username=provider_simulator;Password=<APP_DB_PASSWORD>" --project simulators/CashBridge.Simulators.Provider
dotnet user-secrets set "Bank:ApiKey" "<DEMO_BANK_API_KEY>" --project simulators/CashBridge.Simulators.Provider
dotnet user-secrets set "CashBridge:ClientSecret" "<DEMO_BANK_CLIENT_SECRET>" --project simulators/CashBridge.Simulators.Provider
```

The demo bank opens two accounts, PLN and EUR, with the PIN 1234. The accounts are fictional.

The provider simulator is also the application of the bank's customer. Open it on a phone or in a narrow window next to the ATM. It reads the QR code with the camera, or you can paste the code. Browsers allow the camera only on `localhost` and over HTTPS. The camera uses [jsQR](https://github.com/cozmo/jsQR) (Apache-2.0), stored in the repository with its license.

| Application | Command | Address |
|---|---|---|
| API | `dotnet run --project src/CashBridge.Api` | http://localhost:5100 |
| BackOffice | `dotnet run --project src/CashBridge.BackOffice` | http://localhost:5200 |
| Provider simulator | `dotnet run --project simulators/CashBridge.Simulators.Provider` | http://localhost:5300 |
| Device simulator | `dotnet run --project simulators/CashBridge.Simulators.Device` | http://localhost:5400 |

Each application exposes `/health/live` and `/health/ready`. The BackOffice shows every shared component and transaction state at `/component-preview`.

## Structure

The API is a modular monolith. Each project in `src/Modules` keeps its types `internal` and exposes only its `Contracts` namespace and one registration class. Simulators and the BackOffice talk to the API over HTTP and never reference a module. `tests/CashBridge.ArchitectureTests` enforces these rules.

`src/CashBridge.Ui` is the component library shared by all user interfaces: theme, layout, amounts, transaction states, and texts in English and Polish. It references no other project, so simulators stay independent of platform code. A new text needs an entry in both `.resx` files.
