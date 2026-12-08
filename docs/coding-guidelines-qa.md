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

1. **Frontend:** `npm run lint` (`oxlint`) + `npm --prefix Web.Frontend test` (lotes `<= 1000` pruebas) + `npm run build` + `git diff --exit-code -- Backend.API/wwwroot`.
2. **Backend:** Compilación Release con `TreatWarningsAsErrors=true`.
3. **Suite Completa:** `pwsh scripts/Run-DotNetTestsBatched.ps1 -MaxBatchSize 1000 -Lane All -NoBuild` + recolección/gate de cobertura XML (`scripts/check-coverage.py`).

## 6.3. Ejecución por Lotes (`.NET` y `Web.Frontend`)

### `.NET` (`scripts/Run-DotNetTestsBatched.ps1`)

Particiona `CommandCenter.Tests` en lotes secuenciales (`<= MaxBatchSize` pruebas y filtro `<= 6000` caracteres) y aísla automáticamente `CommandCenter.Tests.WpfDialogServiceTests` en un proceso dedicado.

* **Carriles (`-Lane`):** `NoDocker` (default, excluye tests `Postgres`), `Postgres` (solo carril `Postgres`), `All` (suite completa).
* **Opciones principales:** `-MaxBatchSize <N>` (rango `1..1000`, default `1000`; límite máximo duro `1000`, valores `> 1000` son rechazados), `-NoBuild` (omite compilación previa), `-FailFast` (detiene en el primer lote fallido), `-ResumeFromBatch <N>` (reanuda desde el lote `N`).

```powershell
# Carril sin Docker (default) omitiendo compilación previa
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane NoDocker -MaxBatchSize 1000 -NoBuild

# Solo carril Postgres con corte temprano
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane Postgres -NoBuild -FailFast

# Suite completa (requiere TEST_POSTGRES_CONNECTION) y reanudación desde lote N
pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane All -MaxBatchSize 1000 -NoBuild -ResumeFromBatch <N>
```

### `Web.Frontend` (`Web.Frontend/scripts/run-tests-batched.mjs`)

`npm --prefix Web.Frontend test` ejecuta los archivos `*.test.js` / `*.test.mjs` en lotes acotados (`--max-batch-size=<N>` acepta únicamente el rango `1..1000`, default `1000`; valores `> 1000` son rechazados y cualquier lote real que supere `1000` pruebas falla la ejecución).

```powershell
# Ejecución estándar por lotes (<= 1000 pruebas por lote)
npm --prefix Web.Frontend test

# Sobrescribir tamaño de lote, corte temprano o reanudación (pasar flags tras --)
npm --prefix Web.Frontend test -- --max-batch-size=500 --fail-fast
npm --prefix Web.Frontend test -- --resume-from=<N>

# Ejecutar un único archivo de prueba sin batching
npm --prefix Web.Frontend run test:single -- <archivo>
```
