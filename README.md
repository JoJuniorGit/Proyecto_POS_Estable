# CommandCenter POS

CommandCenter is a single-store point-of-sale system: a .NET 10 backend API, a WPF desktop client, and a
React 19 + Vite web client, backed by PostgreSQL 16/18.

## Run

- Backend: `http://localhost:5000` (HTTP) and `https://localhost:5001` (HTTPS).
- Web dev server: `http://localhost:5173` via `npm --prefix Web.Frontend run dev`.

## Build and test

- Build: `dotnet build CommandCenter.slnx -c Release`
- Focused .NET tests: `pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SalesServiceUnitTests"`
- Fast .NET lane: `pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane FastUnit`
- Full .NET gate: `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`
- Web tests: `npm --prefix Web.Frontend test`

## Deployment

See [`docs/INSTALLATION.md`](docs/INSTALLATION.md), [`docs/INSTALLATION-advanced.md`](docs/INSTALLATION-advanced.md),
and [`docs/LAUNCH_GUIDE.md`](docs/LAUNCH_GUIDE.md); installer and updater details are in [`installer/README.md`](installer/README.md).

## Documentation

| Document | Purpose |
|---|---|
| [`AGENTS.md`](AGENTS.md) | Workflow and quality gates |
| [`architecture-core.md`](architecture-core.md) | System architecture |
| [`architecture-backend.md`](architecture-backend.md) | Backend design |
| [`architecture-web.md`](architecture-web.md) | Web client design |
| [`architecture-wpf.md`](architecture-wpf.md) | Desktop client design |
| [`docs/INSTALLATION.md`](docs/INSTALLATION.md) | Installation |
| [`docs/INSTALLATION-advanced.md`](docs/INSTALLATION-advanced.md) | Advanced operations |
| [`docs/LAUNCH_GUIDE.md`](docs/LAUNCH_GUIDE.md) | Production launch |
