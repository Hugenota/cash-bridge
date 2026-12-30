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
dotnet user-secrets set "Participants:019b6a00-0000-7000-8000-00000000000a:ClientSecret" "<DEMO_BANK_CLIENT_SECRET>" --project src/CashBridge.Api
dotnet user-secrets set "Identity:BackOffice:ClientSecret" "<BACKOFFICE_CLIENT_SECRET>" --project src/CashBridge.Api
dotnet user-secrets set "Identity:Users:admin:Password" "<ADMIN_PASSWORD>" --project src/CashBridge.Api
dotnet user-secrets set "CashBridge:ClientSecret" "<BACKOFFICE_CLIENT_SECRET>" --project src/CashBridge.BackOffice
```

Sign in to the BackOffice as `admin`. It needs the running API. Its session cookie is always `Secure`, which Chrome and Firefox accept on `http://localhost` and Safari does not.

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

The device simulator is an ATM. An administrator adds it with `POST /admin/devices` and gets a one-time code from `POST /admin/devices/{id}/registration-code`. Start the simulator with that code in `Device:RegistrationCode` (or `DEVICE_REGISTRATION_CODE` in `.env`). A new code replaces a revoked key. The simulator creates its private key and keeps it, together with its journal, outside the repository. Open it in a browser window next to the bank's application: the screen of the ATM has a service panel beside it, where you can register the device, load the cassettes, and read the journal. In Development it can also be operated without a screen under `/service`.

With `Demo:Failures=true`, a person can prepare one failure for the next withdrawal: in the service panel of the ATM, or on the `/demo` page of the bank. Anybody who opens a simulator with this setting can do it, so leave it off on a public address.

Every commit on `main` that passes the vulnerability scan is also published as four container images, tagged with the full commit SHA:

```bash
docker compose up -d --wait        # PostgreSQL
docker run --rm --network cashbridge_default -p 127.0.0.1:5100:8080 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e "ConnectionStrings__CashBridge=Host=postgres;Database=cashbridge;Username=cashbridge;Password=<APP_DB_PASSWORD>" \
  -e "Participants__019b6a00-0000-7000-8000-00000000000a__ClientSecret=<DEMO_BANK_CLIENT_SECRET>" \
  -e "Identity__BackOffice__ClientSecret=<BACKOFFICE_CLIENT_SECRET>" \
  -e "Identity__Users__admin__Password=<ADMIN_PASSWORD>" \
  ghcr.io/hugenota/cash-bridge/api:<commit SHA>
```

Each application exposes `/health/live` and `/health/ready`. After the login, the BackOffice shows every shared component and transaction state at `/component-preview`.

The API needs its database: it applies migrations at startup and stops with an error when the database is missing.

## Identity

The API is its own OAuth 2.0 and OpenID Connect server. Partners use client credentials, and employees sign in to the BackOffice with the authorization code flow and PKCE.

The configuration is the complete list of participants, clients, and employees. There are no default secrets, so the API does not start without them. Changing a secret, a password, or a role and restarting the API also ends the tokens issued before.

```bash
curl -s http://localhost:5100/connect/token -d grant_type=client_credentials -d scope=partner.transactions -d client_id=demo-bank -d client_secret=<DEMO_BANK_CLIENT_SECRET>
```

Outside Development the API also needs its own keys. Without them it does not start:

| Setting | How to create it |
|---|---|
| `Identity__SigningKey` | `openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 \| openssl pkcs8 -topk8 -nocrypt -outform DER \| base64 -w0` |
| `Identity__EncryptionKey` | `openssl rand -base64 32` |

## Database migrations

Every module has its own schema and its own migrations. After changing the model of a module, create a migration:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Modules/CashBridge.Transactions --startup-project src/CashBridge.Api --context TransactionsDbContext
```

Then change the generated class from `public` to `internal`, because only `Contracts` may be public. The architecture tests check it.

## Structure

The API is a modular monolith. Each project in `src/Modules` keeps its types `internal` and exposes only its `Contracts` namespace and one registration class. Simulators and the BackOffice talk to the API over HTTP and never reference a module. `tests/CashBridge.ArchitectureTests` enforces these rules.

`src/CashBridge.Ui` is the component library shared by all user interfaces: theme, layout, amounts, transaction states, and texts. It references no other project, so simulators stay independent of platform code. All texts are in English and live in `.resx` files.
