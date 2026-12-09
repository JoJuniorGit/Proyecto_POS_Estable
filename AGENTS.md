# AGENTS.md — CommandCenter POS (V0.1)

Contrato operativo para agentes. Este archivo se inyecta automáticamente.

## Flujo de Trabajo

1.  **Lee las Guías:**
    *   **Core** (siempre): `docs/coding-guidelines-core.md` — reglas universales de código.
    *   **Backend** (si el cambio es .NET): `docs/coding-guidelines-backend.md` — EF Core, persistencia, errores.
    *   **Web** (si el cambio es React): `docs/coding-guidelines-web.md` — componentes, DTOs, estilos.
    *   **WPF** (si el cambio es Desktop): `docs/coding-guidelines-wpf.md` — MVVM, CommunityToolkit, memoria.
    *   **QA** (si el cambio es tests): `docs/coding-guidelines-qa.md` — nomenclatura, cobertura, CI.
    *   **Arquitectura** (si el cambio es estructural): `architecture-core.md`, `architecture-backend.md`, `architecture-web.md`, `architecture-wpf.md` — arquitectura del sistema.
2.  **Carga Skills:** Usa skills de disciplina según el área de cambio.
3.  **Implementa (SDD):** Sigue el flujo `sdd-apply` → `sdd-verify`.
4.  **Verifica:** Compila con `dotnet build CommandCenter.slnx -c Release` (0 errores/0 warnings) y ejecuta pruebas mediante los wrappers con watchdog (`Run-FocusedTests.ps1`, `Run-DotNetTestsBatched.ps1`, `npm --prefix Web.Frontend test`).
5.  **Commitea:** Estilo `feat(8.xx)/fix/refactor(8.xx): ...` referenciando el ANEXO en `docs/reporte.txt`.

## Ejecución Obligatoria de Pruebas (Agentes Desatendidos)

Para evitar procesos `testhost`/`vstest`/`node` colgados y consumo excesivo de memoria:

-   **Prohibido `dotnet test` crudo sin `--blame-hang-timeout`:** En desarrollo y compuertas de agentes, usa siempre los wrappers con watchdog de árbol de procesos (ver `docs/coding-guidelines-qa.md` §6.3).
-   **Iteración `.NET` (inner-loop focalizado):** `pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~<Clase>"` (default `Debug`, `--blame-hang-timeout 20s`, watchdog duro `90s`; añade `-NoBuild` si ya compilaste).
-   **Verificación rápida tras cada frente:** `pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane FastUnit` (añade `-Lane WpfUi` si tocaste vistas, controles o diálogos WPF).
-   **Compuerta final `.NET`:** `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` (rango duro `1..1000`, watchdog `900s` para `Postgres`/`All`, `180s` para `NoDocker`/`FastUnit` y `90s` para `WpfUi`, `--blame-hang-timeout 30s`; `-ReportSlowest <N>` disponible).
-   **`Web.Frontend` (siempre secuencial respecto a `.NET`, nunca en paralelo):**
    *   Focalizado: `npm --prefix Web.Frontend run test:focused -- <archivo>`
    *   Suite completa por lotes: `npm --prefix Web.Frontend test`
    *   Banderas del runner: `--test-timeout-ms=15000`, `--batch-timeout-ms=90000`, `--concurrency=<N>` y `--max-batch-size=<1..1000>` (límite duro `1000`).

## Reglas Críticas (Resumen)

Para el detalle completo, consulta siempre el archivo core `docs/coding-guidelines-core.md`.

-   **Integridad:** Solo `decimal` para dinero. Nunca recalcules historial con tasa actual.
-   **Datos:** Entidades EF nunca al cliente (usa DTOs). Usa `AsNoTracking` y `AsSplitQuery`.
-   **Código:** Sin `async void` en servicios. Comentarios explicativos permitidos: documentá el *por qué* cuando no se lee del código o cuando haya una decisión/trazabilidad que preservar; evitá narrar lo obvio y no repitas el nombre del método. Los marcadores `8.x-*` se conservan.
-   **Seguridad:** RBAC estricto (`Driver` bloqueado en ventas/caja). Errores vía `ProblemDetails`.

## Done (Checklist)

-   [ ] `dotnet build CommandCenter.slnx -c Release` (0 errors, 0 warnings).
-   [ ] `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` (y `-Lane Postgres` si aplica) y `npm --prefix Web.Frontend test` al 100%.
-   [ ] Cobertura: Core ≥0.70, Sales ≥0.80, Inventory ≥0.72.
-   [ ] ANEXO registrado en `docs/reporte.txt`.

## Commits, Hooks y `--no-verify`

-   **Hooks versionados:** viven en `.githooks/`. Activación por clon: `git config core.hooksPath .githooks`.
-   **`pre-commit`:** sin revisión con IA. Reservado para checks rápidos y deterministas (segundos), nunca minutos.
-   **`pre-push`:** GGA es **opt-in**: por defecto el push no corre revisión con IA (decisión del mantenedor). Para activarlo: `git config gga.prePush true`, y entonces ejecuta `gga run --pr-mode --diff-only` (o `gga run --ci` si no hay rama base). Bypass puntual: `git push --no-verify`.
-   **`--no-verify`:** se permite solo con autorización explícita del mantenedor. Casos válidos: (a) GGA reporta hallazgos preexistentes fuera del alcance del work unit; (b) el review excede el presupuesto de tiempo del commit.
-   **Evidencia sustituta obligatoria** al usar `--no-verify`: `dotnet build CommandCenter.slnx -c Release` (0/0), `Run-DotNetTestsBatched.ps1` al 100%, `npm --prefix Web.Frontend test` + `npm --prefix Web.Frontend run lint` si toca Web, y `scripts/check-coverage.py` dentro de umbral.
-   **Registro:** la excepción se documenta en la sección GGA del ANEXO correspondiente en `docs/reporte.txt`, indicando qué se corrió y qué no. Nunca afirmar un veredicto de GGA que no se ejecutó hasta completitud.
