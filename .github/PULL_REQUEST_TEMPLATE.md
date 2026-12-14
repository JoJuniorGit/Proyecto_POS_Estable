## Resumen

Describe brevemente qué resuelve este cambio y por qué es necesario.

## Tipo de cambio

- [ ] `feat` (nueva funcionalidad)
- [ ] `fix` (corrección de error)
- [ ] `refactor` (mejora interna sin cambio funcional)
- [ ] `docs` (documentación)
- [ ] `test` / `chore` (pruebas, CI o mantenimiento)

## Área afectada

- [ ] `Backend.API` / `Core` / `Sales.Module` / `Inventory.Module`
- [ ] `Desktop.Client` / `UpdaterService`
- [ ] `Web.Frontend`
- [ ] Instalador / Scripts / CI / Documentación

## Verificación obligatoria

Marca lo que ejecutaste localmente tras el último cambio:

- [ ] `dotnet build CommandCenter.slnx -c Release` (0 errores, 0 warnings)
- [ ] `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`
- [ ] `npm --prefix Web.Frontend test` y `npm --prefix Web.Frontend run lint` (si aplica a `Web.Frontend`)
- [ ] Confirmado que no se incluyen secretos (`secrets.json`, `.env`, `*.pfx`) ni datos sensibles
