# Coding Guidelines — QA / Tests / CI/CD

> Sección de aseguramiento de calidad. Aplica a cambios en pruebas, cobertura y pipelines.

---

## 6.1. Estándar de Pruebas Automatizadas

* **Nomenclatura:** `Metodo_Escenario_ResultadoEsperado`
  *Ejemplo:* `RegisterDeliveryOrderAsync_WhenOrderIdZero_ThrowsArgumentException`
* **Cobertura Mínima:**
  * `Core ≥ 0.70`
  * `Sales.Module ≥ 0.80`
  * `Inventory.Module ≥ 0.72`
  * Excluye `*.Migrations.*` (verificación por smoke `MigrateAsync`).
* **Pruebas de Integración:**
  * CI: sobre `postgres:16` con `TEST_POSTGRES_CONNECTION`.
  * Local: PostgreSQL local o Testcontainers.
  * **Carril Postgres sin credencial local (8.201):** `pwsh scripts/test-postgres-lane.ps1`.
    Crea un clúster desechable con `initdb` (trust local, puerto 55432), corre el filtro
    `~Postgres` con `TEST_POSTGRES_CONNECTION` apuntando a ese clúster y lo detiene al final.
    No modifica el servidor PostgreSQL instalado. Opciones: `-Port`, `-DataDir`, `-Cleanup`.

## 6.2. Pipeline CI/CD (`ci.yml`)

1. **Frontend:** `npm run lint` (`oxlint`) + `npm --prefix Web.Frontend test` (lotes `<= 1000` pruebas, timeout `15000 ms` por test y watchdog `90000 ms` por lote) + `npm run build` + aserción en CI de que `Backend.API/wwwroot/index.html` y `Backend.API/wwwroot/assets` existen y no están vacíos. `Backend.API/wwwroot/` es **generado en build/release time** (`npm --prefix Web.Frontend run build` / `scripts/build-release.ps1`), **no se versiona** (ignorado en `.gitignore`); el target `CheckWebBundleBeforePublish` de `Backend.API.csproj` falla el publish si el bundle falta (escape: `-p:SkipWebBundleCheck=true`).
2. **Backend:** Compilación Release con `TreatWarningsAsErrors=true`.
3. **Suite Completa:** `pwsh scripts/Run-DotNetTestsBatched.ps1 -MaxBatchSize 1000 -Lane All -NoBuild -TestHangSeconds 30` + recolección/gate de cobertura XML (`dotnet test ... --blame-hang --blame-hang-timeout 30s --blame-hang-dump-type none` y `scripts/check-coverage.py`).

## 6.3. Ejecución Segura y por Lotes (`.NET` y `Web.Frontend`)

> **Regla obligatoria para agentes desatendidos:** Queda **prohibido** invocar `dotnet test` crudo sin `--blame-hang-timeout`. Usa siempre los wrappers oficiales con watchdog externo de árbol de procesos y limpia cualquier archivo temporal al finalizar. Nunca ejecutes corridas `.NET` y `Web.Frontend` en paralelo.

### `.NET` — Inner-Loop Focalizado (`scripts/Run-FocusedTests.ps1`)

Runner rápido anti-cuelgue para iteraciones de desarrollo sobre filtros puntuales:

* **Defaults:** `-Configuration Debug`, `-TestHangSeconds 20` (`--blame-hang-timeout 20s --blame-hang-dump-type none`), `-HardTimeoutSeconds 90` (watchdog externo que mata el árbol de procesos con `taskkill /T /F` en Windows y analiza `Sequence_*.xml` si hay timeout).
* **Seguridad de filtro:** Falla explícitamente si `0` pruebas coinciden con `-Filter` y siempre elimina su directorio temporal de resultados (`.trx` / `Sequence_*.xml`).

```powershell
# Compilar y ejecutar un filtro puntual en Debug (watchdog 20s/90s)
pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SalesServiceUnitTests"

# Re-ejecutar omitiendo compilación cuando no hubo cambios pendientes
pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SalesServiceUnitTests" -NoBuild
```

### `.NET` — Carriles y Lotes (`scripts/Run-DotNetTestsBatched.ps1`)

Particiona `CommandCenter.Tests` en lotes secuenciales (`<= MaxBatchSize` pruebas y filtro `<= 6000` caracteres), aislando automáticamente `WpfDialogServiceTests` y `BulkPriceUpdateTests` en procesos dedicados.

* **Carriles (`-Lane`):**
  * `FastUnit`: verificación rápida tras cada frente (excluye `Postgres`, `WpfUi`, `Slow` y `.Integration.`).
  * `WpfUi`: pruebas de vistas/controles/diálogos WPF (`Lane=WpfUi|FullyQualifiedName~CommandCenter.Tests.WpfDialogServiceTests.`).
  * `NoDocker` (default): compuerta completa local sin Docker (excluye tests `Postgres`).
  * `Postgres`: solo carril `Postgres` (requiere `TEST_POSTGRES_CONNECTION`).
  * `All`: suite completa (opcionalmente acotada con `-Filter`).
* **Opciones principales y watchdogs:**
  * `-MaxBatchSize <N>`: rango duro `1..1000` (default `1000`; valores `> 1000` son rechazados).
  * `-TestHangSeconds <N>`: `--blame-hang-timeout` por test (default `30` s, `--blame-hang-dump-type none`).
  * `-BatchTimeoutSeconds <N>`: watchdog de árbol por lote (`0` = automático: **`900s`** para carriles `Postgres`/`All`, **`180s`** para `NoDocker`/`FastUnit` y **`90s`** para carril `WpfUi` o lotes `*Wpf*`).
  * `-ReportSlowest <N>`: reporta el Top `N` de pruebas más lentas usando `.trx` temporales (limpiados al final de cada lote).
  * `-NoBuild`, `-FailFast`, `-ResumeFromBatch <N>`.

```powershell
# Verificación rápida tras un frente (.NET)
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane FastUnit

# Si se tocaron vistas, controles o diálogos WPF (watchdog 90s)
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane WpfUi

# Compuerta final local sin Docker (Release, lotes <= 1000, hang 30s, watchdog 180s/90s)
pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000

# Compuerta final con Top 15 de tiempos más lentos
pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000 -ReportSlowest 15

# Solo carril Postgres con corte temprano y reanudación desde lote N
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane Postgres -NoBuild -FailFast
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane All -MaxBatchSize 1000 -NoBuild -ResumeFromBatch <N>
```

### `Web.Frontend` (`Web.Frontend/scripts/run-tests-batched.mjs`)

`npm --prefix Web.Frontend test` ejecuta los archivos `*.test.js` / `*.test.mjs` en lotes acotados (`--max-batch-size=<N>` acepta únicamente el rango duro `1..1000`, default `1000`; valores `> 1000` son rechazados y cualquier lote real que supere `1000` pruebas falla la ejecución).

* **Watchdogs y concurrencia por defecto:**
  * `--test-timeout-ms=15000`: timeout por prueba individual (`node --test-timeout=15000`).
  * `--batch-timeout-ms=90000`: watchdog externo por lote; ante timeout mata todo el árbol de procesos (incluyendo procesos nietos) e imprime `[TIMEOUT]` con los archivos del lote.
  * `--concurrency=<N>`: concurrencia por lote (`--test-concurrency=<N>`, default `min(4, cpus)`).
  * `--fail-fast`, `--resume-from=<N>`.

```powershell
# Iteración focalizada sobre un archivo de prueba (con timeout 15s/90s)
npm --prefix Web.Frontend run test:focused -- src/services/api.timeoutRetry.test.js

# Ejecución estándar por lotes (<= 1000 pruebas por lote, watchdogs 15s/90s)
npm --prefix Web.Frontend test

# Sobrescribir límite, watchdogs, concurrencia, corte temprano o reanudación (tras --)
npm --prefix Web.Frontend test -- --max-batch-size=500 --test-timeout-ms=15000 --batch-timeout-ms=90000 --concurrency=2 --fail-fast
npm --prefix Web.Frontend test -- --resume-from=<N>

# Ejecutar un único archivo de prueba directo sin wrapper de lotes
npm --prefix Web.Frontend run test:single -- <archivo>
```
