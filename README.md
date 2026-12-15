# CommandCenter POS

[![CI Pipeline](https://github.com/JoJuniorGit/Proyecto_POS_Estable/actions/workflows/ci.yml/badge.svg)](https://github.com/JoJuniorGit/Proyecto_POS_Estable/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)
![React 19](https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=black)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16%20%7C%2018-4169E1?logo=postgresql&logoColor=white)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

**CommandCenter POS** es un sistema punto de venta (*Point of Sale*) *open-source* y *self-hosted* diseñado para comercios de tienda única con operación multimoneda (**USD / Bs.S**). Combina un backend central en **ASP.NET Core 10** con **PostgreSQL**, un cliente de escritorio nativo en **WPF (.NET 10)** y un cliente web responsivo en **React 19 + Vite**.

Está pensado para negocios que requieren precisión financiera (`decimal`), tolerancia a operación en red local (LAN), control estricto de caja e inventario, y sincronización en tiempo real entre múltiples cajas y dispositivos móviles.

---

## Tabla de Contenidos

- [Características Principales](#-características-principales)
- [Arquitectura y Stack Tecnológico](#-arquitectura-y-stack-tecnológico)
- [Inicio Rápido (Desarrollo Local)](#-inicio-rápido-desarrollo-local)
- [Recomendaciones de Uso y Buenas Prácticas](#-recomendaciones-de-uso-y-buenas-prácticas)
- [Compilación y Pruebas (Quality Gates)](#-compilación-y-pruebas-quality-gates)
- [Despliegue en Producción](#-despliegue-en-producción)
- [Documentación del Proyecto](#-documentación-del-proyecto)
- [Contribuir y Seguridad](#-contribuir-y-seguridad)

---

## ✨ Características Principales

| Área | Capacidades implementadas |
| :--- | :--- |
| **Ventas, Caja y Cierres** | Checkout multimoneda, pagos mixtos, devoluciones (`SalesReturns`), pedidos en espera con bloqueo exclusivo (`claim`/`release`), sesiones de caja, turnos, caja chica, recibos y cierre diario. |
| **Motor Multimoneda (USD / Bs.S)** | Sincronización configurable de tasa **BCV**, difusión en tiempo real vía **SignalR** (`/hubs/exchange-rate`), perfiles monetarios y **snapshots inmutables** en el historial de ventas (la tasa vigente queda congelada por transacción). |
| **Inventario y Proveedores** | Catálogo de productos y variantes, importación/exportación, ajuste masivo de precios, conteos físicos (`StockCounts`), movimientos de inventario, métricas de rotación/rentabilidad y facturas de proveedores (con soporte OCR vía Tesseract en backend). |
| **Clientes, Créditos y Entregas** | Cuentas por cobrar (`Receivables`), gestión de crédito de clientes (`CustomerCredit`) y seguimiento de entregas/retiros en tienda (`Deliveries`). |
| **Seguridad y Control de Acceso** | Autenticación **JWT**, **RBAC** estricto (`Admin`, `Manager`, `Cashier`, `Driver`, bloqueando a `Driver` en ventas y caja), cambio obligatorio de contraseña semilla en el primer ingreso, secretos aislados en `secrets.json` con ACL y emparejamiento QR (`/api/pairing/*`). |
| **Despliegue y Operación Windows** | Instalador **Inno Setup 6/7**, servicio de Windows vía **NSSM** (`PosBackendService`), auto-actualizador para escritorio (`UpdaterService`), respaldos diarios de PostgreSQL y monitor de salud (`/health`, `/api/health/*`). |

---

## 🏗 Arquitectura y Stack Tecnológico

```mermaid
flowchart TB
    DB["PostgreSQL 16/18 - CommandCenterDb (InventoryDbContext + SalesDbContext)"]
    API["Backend.API (ASP.NET Core 10 - REST + SignalR + Background Jobs)"]
    WEB["Web.Frontend (React 19 + Vite 8 - Cajas Web y Moviles)"]
    WPF["Desktop.Client (WPF .NET 10 - Caja Principal y Admin)"]
    UPD["UpdaterService (Auto-actualizacion WPF)"]

    DB <-->|"EF Core + Npgsql"| API
    API <-->|"HTTP / HTTPS + SignalR"| WEB
    API <-->|"HTTPS + TLS Pinning + SignalR"| WPF
    API -.->|"Manifiestos de version"| UPD
    UPD -.->|"Actualiza binarios"| WPF
```

### Stack Verificado

| Componente | Tecnología y Versión |
| :--- | :--- |
| **Backend API** | `.NET 10` (`net10.0`), ASP.NET Core 10, Entity Framework Core `10.0.4`, Npgsql `10.0.3`, SignalR, Swashbuckle/OpenAPI |
| **Desktop Client** | WPF (`net10.0-windows`), `CommunityToolkit.Mvvm 8.4.0`, `MaterialDesignThemes 5.3.0`, `ZXing.Net` |
| **Web Frontend** | React `19.2.7`, Vite `8.3.6`, `@microsoft/signalr 10.0.5`, `@zxing/library 0.23.0` (requiere Node.js `>= 24`) |
| **Base de Datos** | PostgreSQL 16 o 18 (`InventoryDbContext` y `SalesDbContext`) |
| **Instalación y QA** | Inno Setup 6/7, NSSM v2.24+, xUnit `2.9.3`, FlaUI, Playwright `1.51.0`, `oxlint` |

---

## 🚀 Inicio Rápido (Desarrollo Local)

### 1. Requisitos previos

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (el cliente WPF y los tests requieren Windows)
- [Node.js >= 24](https://nodejs.org/) y `npm` (para `Web.Frontend`)
- [PostgreSQL 16 o 18](https://www.postgresql.org/download/) en ejecución local (usuario con permisos `CREATEDB` y `CREATEROLE` para inicialización)

### 2. Clonar y compilar la solución

```powershell
git clone https://github.com/JoJuniorGit/Proyecto_POS_Estable.git
cd Proyecto_POS_Estable
dotnet restore CommandCenter.slnx
dotnet build CommandCenter.slnx -c Release
```

### 3. Configurar secretos locales (sin versionar)

Nunca guardes credenciales en `appsettings.json`. En desarrollo, usa **User Secrets** en `Backend.API` o un archivo local `Backend.API/secrets.json` (ignorado por Git):

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=localhost;Port=5432;Database=CommandCenterDb;Username=postgres;Password=<tu-clave>"
  },
  "SystemSettings": {
    "AdminSeedPassword": "<clave-temporal-inicial>"
  },
  "JwtSettings": {
    "Key": "<clave-aleatoria-minimo-32-caracteres>"
  }
}
```

### 4. Levantar los servicios

Ejecuta cada componente en una terminal independiente:

```powershell
# 1) Backend API: escucha en http://localhost:5000 y https://localhost:5001
dotnet run --project Backend.API --launch-profile https

# 2) Web Frontend: servidor de desarrollo Vite en http://localhost:5173
npm --prefix Web.Frontend install
npm --prefix Web.Frontend run dev

# 3) Desktop Client (opcional, Windows)
dotnet run --project Desktop.Client
```

> [!IMPORTANT]
> Al iniciar sesión por primera vez con el administrador semilla (`Admin`), el backend responderá `403` con `requiresPasswordChange` hasta que definas una nueva contraseña definitiva.

---

## 💡 Recomendaciones de Uso y Buenas Prácticas

1. **Elige el cliente adecuado por estación:**
   - Usa **`Desktop.Client` (WPF)** en la caja principal y puestos administrativos intensivos (atajos de teclado POS, *TLS pinning* con DPAPI y actualización automática).
   - Usa **`Web.Frontend`** en cajas secundarias, tablets y teléfonos conectados a la red local del negocio.
2. **Habilita HTTPS para escáner de cámara en dispositivos móviles:**
   - Los navegadores móviles bloquean la cámara (`@zxing/library`) sobre HTTP plano. En LAN, usa el puerto `5001` con certificado generado por [`scripts/create-https-cert.ps1`](scripts/create-https-cert.ps1) o despliega el reverse proxy TLS con Caddy en el puerto `8443` ([`docs/REVERSE_PROXY.md`](docs/REVERSE_PROXY.md)).
3. **Aísla la red y protege secretos:**
   - Limita el firewall de los puertos `5000`/`5001` a `localsubnet` (como configura el instalador).
   - Nunca subas `secrets.json`, `.env` ni certificados `*.pfx` al repositorio (están bloqueados en `.gitignore` y el build de release aborta si detecta literales o `.pfx`).
4. **Ajusta la sincronización BCV según conectividad:**
   - Configura `BcvSettings:AutoSyncIntervalMinutes` en `120` para sincronización automática periódica, o en `0` si el comercio opera sin acceso a internet y actualizará la tasa manualmente.
5. **Activa respaldos diarios y vigilancia de salud:**
   - Verifica que la tarea programada de backup PostgreSQL (`scripts/backup-postgres.ps1`) esté activa y consulta [`docs/monitor-health.ps1`](docs/monitor-health.ps1) (o su modo `-Dashboard`) para monitorear `/health` y la frescura del último respaldo en `/api/health/details`.

---

## 🧪 Compilación y Pruebas (Quality Gates)

Para evitar procesos `testhost`/`vstest` colgados, usa siempre los wrappers del repositorio en lugar de `dotnet test` sin timeout:

| Propósito | Comando |
| :--- | :--- |
| **Compilación Release (0 warnings)** | `dotnet build CommandCenter.slnx -c Release` |
| **Pruebas .NET focalizadas** | `pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SalesServiceUnitTests"` |
| **Carril rápido .NET** | `pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane FastUnit` |
| **Compuerta completa .NET (sin Docker)** | `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` |
| **Pruebas Web (secuencial a .NET)** | `npm --prefix Web.Frontend test` |
| **Linter Web (`oxlint`)** | `npm --prefix Web.Frontend run lint` |
| **Verificación de cobertura** | `python scripts/check-coverage.py` |

> [!NOTE]
> El pipeline de CI ([`.github/workflows/ci.yml`](.github/workflows/ci.yml)) corre sobre `windows-2025` con PostgreSQL preinstalado porque la solución incluye proyectos WPF (`net10.0-windows`).

---

## 📦 Despliegue en Producción

Para generar el paquete de producción (`publish\BackendAPI`, `publish\DesktopClient`, `publish\UpdaterService`) con verificación de secretos, firma ECDsa P-256 del paquete de actualización y compilación opcional del instalador Inno Setup:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -SigningKeyPath C:\ruta\segura\updater-private.pem [-ReleaseVersion 1.2.3]
```

> [!NOTE]
> `-SigningKeyPath` (alias de `-UpdaterSigningKeyPath`, o la variable de entorno `UPDATER_SIGNING_PRIVATE_KEY`) es obligatorio en builds de producción porque `UpdaterService` rechaza paquetes sin manifiesto firmado. Usa `-AllowUnsignedUpdate` únicamente para compilaciones locales de desarrollo sin firma.

Consulta las guías operativas detalladas:

- [`docs/INSTALLATION.md`](docs/INSTALLATION.md) — Instalación base, configuración de `secrets.json`, certificado HTTPS, NSSM y checklist de verificación.
- [`docs/INSTALLATION-advanced.md`](docs/INSTALLATION-advanced.md) — Respaldos, recuperación ante desastres, runbooks y pruebas de carga.
- [`docs/LAUNCH_GUIDE.md`](docs/LAUNCH_GUIDE.md) — Monitoreo externo, alertas de RPO/disponibilidad y dashboard de salud.
- [`docs/REVERSE_PROXY.md`](docs/REVERSE_PROXY.md) — Terminación TLS con Caddy en puerto `8443` delante de Kestrel.
- [`installer/README.md`](installer/README.md) — Compilación del instalador Inno Setup (`installer/setup.iss`) y política de actualización de NSSM.

---

## 📚 Documentación del Proyecto

| Documento | Propósito |
| :--- | :--- |
| [`AGENTS.md`](AGENTS.md) | Flujo de trabajo, reglas críticas y comandos obligatorios de verificación |
| [`architecture-core.md`](architecture-core.md) | Arquitectura general, grafo de dependencias y puertos del sistema |
| [`architecture-backend.md`](architecture-backend.md) | Diseño del backend (.NET 10, módulos, EF Core, SignalR) |
| [`architecture-web.md`](architecture-web.md) | Diseño del cliente web (React 19, Vite, hooks POS) |
| [`architecture-wpf.md`](architecture-wpf.md) | Diseño del cliente de escritorio (WPF, MVVM, resiliencia) |
| [`docs/coding-guidelines-core.md`](docs/coding-guidelines-core.md) | Estándares universales de código y calidad |

---

## 🤝 Contribuir y Seguridad

- **Contribuciones:** Revisa [`CONTRIBUTING.md`](CONTRIBUTING.md) y utiliza las plantillas de [Issues](.github/ISSUE_TEMPLATE/bug_report.md) y [Pull Requests](.github/PULL_REQUEST_TEMPLATE.md).
- **Seguridad:** Si detectas una vulnerabilidad, consulta [`SECURITY.md`](SECURITY.md) antes de reportarla públicamente.
- **Licencia:** Distribuido bajo la licencia [MIT](LICENSE).
