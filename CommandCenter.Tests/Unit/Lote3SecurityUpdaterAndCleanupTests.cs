using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using UpdaterService;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pruebas unitarias para el Lote 3 (Seguridad de Pairing, UpdaterService y Limpieza):
/// - PairingController rechaza peticiones anónimas con RemoteIp=127.0.0.1 y LocalIp=127.0.0.1 cuando
///   existe cabecera X-Forwarded-For o X-Forwarded-Host.
/// - UpdatePackageExtractor compara la ruta relativa normalizada y preserva ./appsettings.Production.json.
/// - UpdaterService.Program.Main retorna código de salida distinto de 0 en toda ruta de fallo.
/// - GET /api/sales/idempotency/stats lee contadores acumulados compartidos entre scopes HTTP.
/// </summary>
public sealed class Lote3SecurityUpdaterAndCleanupTests
{
    private static PairingController CreatePairingController(HttpContext httpContext)
    {
        var discovery = new Mock<INetworkDiscoveryService>();
        discovery.Setup(d => d.GetPairingInfo(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string>()))
            .Returns(new ServerPairingInfo { HttpPort = 5000, HttpsPort = 5001 });

        var controller = new PairingController(
            discovery.Object,
            new ConfigurationBuilder().Build(),
            new HttpsRuntimeInfo(Enabled: false, HttpPort: 5000, HttpsPort: 5001));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.10")]
    [InlineData("X-Forwarded-Host", "pos.example.com")]
    public async Task P1_PairingController_LoopbackRemoteAndLocalWithProxyHeader_RequiresAuth(string headerName, string headerValue)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        httpContext.Connection.LocalIpAddress = IPAddress.Loopback;
        httpContext.Request.Headers[headerName] = headerValue;

        var controller = CreatePairingController(httpContext);
        var result = await controller.GetPairingInfo();

        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal((int)HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task P1_PairingController_PureLoopbackWithoutProxyHeaders_AllowsLocalAnonymous()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        httpContext.Connection.LocalIpAddress = IPAddress.Loopback;

        var controller = CreatePairingController(httpContext);
        var result = await controller.GetPairingInfo();

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public void P2_UpdatePackageExtractor_PreservesDotSlashAppSettingsProductionAndDevelopment()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "Lote3Extractor_" + Guid.NewGuid().ToString("N"));
        string targetDir = Path.Combine(tempRoot, "target");
        Directory.CreateDirectory(targetDir);

        try
        {
            string prodConfigPath = Path.Combine(targetDir, "appsettings.Production.json");
            string devConfigPath = Path.Combine(targetDir, "appsettings.Development.json");
            File.WriteAllText(prodConfigPath, "{ \"Preserved\": \"prod\" }");
            File.WriteAllText(devConfigPath, "{ \"Preserved\": \"dev\" }");

            string zipPath = Path.Combine(tempRoot, "update.zip");
            using (var zipStream = new FileStream(zipPath, FileMode.Create))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                using (var w1 = new StreamWriter(archive.CreateEntry("./appsettings.Production.json").Open()))
                {
                    w1.Write("{ \"Overwritten\": true }");
                }
                using (var w2 = new StreamWriter(archive.CreateEntry("./appsettings.Development.json").Open()))
                {
                    w2.Write("{ \"Overwritten\": true }");
                }
                using (var w3 = new StreamWriter(archive.CreateEntry("Backend.API.dll").Open()))
                {
                    w3.Write("NEW_BINARY");
                }
            }

            UpdatePackageExtractor.Extract(
                zipPath,
                targetDir,
                backupBaseDirectory: Path.Combine(tempRoot, "Backups")).DeleteBackup();

            Assert.Contains("\"Preserved\": \"prod\"", File.ReadAllText(prodConfigPath));
            Assert.Contains("\"Preserved\": \"dev\"", File.ReadAllText(devConfigPath));
            Assert.Equal("NEW_BINARY", File.ReadAllText(Path.Combine(targetDir, "Backend.API.dll")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void P2_UpdaterProgramMain_ReturnsNonZeroExitCodeOnFailurePaths()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "Lote3MainExit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Servicio no permitido -> exit 1
            int badServiceExit = UpdaterService.Program.Main(new[]
            {
                "--serviceName", "MaliciousService",
                "--targetDir", tempRoot,
                "--package", Path.Combine(tempRoot, "missing.zip"),
                "--hash", "deadbeef"
            });
            Assert.NotEqual(0, badServiceExit);

            // 2. Paquete inexistente -> exit 1
            int missingPkgExit = UpdaterService.Program.Main(new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", tempRoot,
                "--package", Path.Combine(tempRoot, "missing.zip"),
                "--hash", "deadbeef"
            });
            Assert.NotEqual(0, missingPkgExit);

            // 3. Hash inválido para paquete real -> exit 1
            string zipPath = Path.Combine(tempRoot, "pkg.zip");
            File.WriteAllText(zipPath, "fake zip bytes");
            int badHashExit = UpdaterService.Program.Main(new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", tempRoot,
                "--package", zipPath,
                "--hash", "0000000000000000000000000000000000000000000000000000000000000000"
            });
            Assert.NotEqual(0, badHashExit);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P3_IdempotencyStats_SharedMetricsAccumulateAcrossScopedInstances()
    {
        string dbName = "Lote3Idem_" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddSingleton<IdempotencyMetrics>();
        services.AddScoped(_ => TestDatabaseFactory.CreateSalesDbContext(dbName));
        services.AddScoped<IIdempotencyService>(sp =>
            new IdempotencyService(
                sp.GetRequiredService<SalesDbContext>(),
                TimeSpan.FromHours(24),
                sp.GetRequiredService<IdempotencyMetrics>()));

        await using var provider = services.BuildServiceProvider();

        string key = "lote3-k1";
        string path = "/api/sales/1/complete";
        byte[] payloadHash = IdempotencyService.ComputePayloadHash("POST", path, Encoding.UTF8.GetBytes("{\"ok\":true}"));
        byte[] tamperedHash = IdempotencyService.ComputePayloadHash("POST", path, Encoding.UTF8.GetBytes("{\"ok\":false}"));

        // Scope 1: genera 1 miss + 1 hit + 1 conflict.
        using (var scope1 = provider.CreateScope())
        {
            var idem1 = scope1.ServiceProvider.GetRequiredService<IIdempotencyService>();
            Assert.True((await idem1.CheckAsync(key, path, payloadHash)).IsNew);
            await idem1.RegisterSuccessAsync(key, path, payloadHash, 200, "{}");
            Assert.True((await idem1.CheckAsync(key, path, payloadHash)).IsReplay);
            Assert.True((await idem1.CheckAsync(key, path, tamperedHash)).IsMismatch);
        }

        // Scope 2 (nueva petición GET /api/sales/idempotency/stats): debe leer 1/1/1, no 0/0/0.
        using (var scope2 = provider.CreateScope())
        {
            var idem2 = scope2.ServiceProvider.GetRequiredService<IIdempotencyService>();
            var controller = new SalesController(
                Mock.Of<ISalesService>(),
                Mock.Of<ICurrentUserService>(),
                idem2);

            var ok = Assert.IsType<OkObjectResult>(controller.GetIdempotencyStats());
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
            Assert.Equal(1L, json.RootElement.GetProperty("Hits").GetInt64());
            Assert.Equal(1L, json.RootElement.GetProperty("Misses").GetInt64());
            Assert.Equal(1L, json.RootElement.GetProperty("Conflicts").GetInt64());
        }
    }
}
