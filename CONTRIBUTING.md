# Contribuir a CommandCenter POS

¡Gracias por tu interés en contribuir! Este proyecto aplica reglas estrictas de integridad financiera, seguridad y verificación automatizada.

## 1. Antes de Empezar

1. Lee [`AGENTS.md`](AGENTS.md) para conocer el flujo operativo y los *quality gates*.
2. Consulta las guías técnicas según el área que vayas a modificar:
   - Universal: [`docs/coding-guidelines-core.md`](docs/coding-guidelines-core.md)
   - Backend (.NET 10 / EF Core): [`docs/coding-guidelines-backend.md`](docs/coding-guidelines-backend.md)
   - Web (React 19 / Vite): [`docs/coding-guidelines-web.md`](docs/coding-guidelines-web.md)
   - Desktop (WPF): [`docs/coding-guidelines-wpf.md`](docs/coding-guidelines-wpf.md)
   - Pruebas y QA: [`docs/coding-guidelines-qa.md`](docs/coding-guidelines-qa.md)

## 2. Reglas Innegociables

- **Aritmética monetaria:** Usa siempre `decimal` para dinero. Nunca recalcules historial de ventas con la tasa de cambio actual.
- **Límites de capas:** No expongas entidades de Entity Framework directamente en endpoints; usa DTOs. Usa `.AsNoTracking()` y `.AsSplitQuery()` en consultas de lectura cuando corresponda.
- **Seguridad:** Mantén el control RBAC estricto (`Driver` bloqueado en ventas/caja) y retorna errores estándar vía `ProblemDetails`.
- **Cero secretos en Git:** Nunca incluyas `secrets.json`, `.env`, claves JWT ni certificados `*.pfx` en tus commits.

## 3. Flujo de Trabajo y Verificación

1. Crea una rama desde la rama de integración activa (por ejemplo `V0.15` o `main`, según corresponda).
2. Ejecuta los checks obligatorios antes de abrir un Pull Request (ejecutando Web de forma secuencial respecto a .NET):

```powershell
# Compilación sin warnings (TreatWarningsAsErrors está activo)
dotnet build CommandCenter.slnx -c Release

# Pruebas .NET por lotes con watchdog
pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000

# Si modificaste código Web (ejecutar por separado después de .NET)
npm --prefix Web.Frontend test
npm --prefix Web.Frontend run lint
```

3. Usa mensajes de commit claros siguiendo estilo convencional (`feat(...): ...`, `fix(...): ...`, `refactor(...): ...`, `docs(...): ...`).
4. Abre tu Pull Request completando la plantilla en [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md).
