using System.Diagnostics;
using System.Text.Json;
using PilotUiAutomation;

Uia.EnableDpiAwareness();
var repoRoot = args.FirstOrDefault(a => a.StartsWith("--repo=", StringComparison.Ordinal))?.Split('=', 2)[1]
               ?? Directory.GetCurrentDirectory();
var only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?.Split('=', 2)[1] ?? "all";

Console.WriteLine($"[pilot-wpf] repo={repoRoot} only={only}");

if (args.FirstOrDefault(a => a.StartsWith("--render-pdfs=", StringComparison.Ordinal)) is { } renderArg)
{
    var pdfDir = renderArg.Split('=', 2)[1];
    var outDir = Path.Combine(pdfDir, "render");
    Directory.CreateDirectory(outDir);
    var rendered = new List<object>();
    var pdfFiles = Directory.GetFiles(pdfDir, "*.pdf");
    foreach (var pdf in pdfFiles)
    {
        var bytes = File.ReadAllBytes(pdf);
        var pages = PDFtoImage.Conversion.GetPageCount(bytes);
        var baseName = Path.GetFileNameWithoutExtension(pdf);
        for (int i = 0; i < pages; i++)
        {
            var outPath = Path.Combine(outDir, $"{baseName}-page-{i + 1}.png");
            PDFtoImage.Conversion.SavePng(outPath, bytes, i, null, new PDFtoImage.RenderOptions { Dpi = 144 });
            rendered.Add(new { pdf = Path.GetFileName(pdf), page = i + 1, png = outPath, bytes = new FileInfo(outPath).Length });
        }
    }
    File.WriteAllText(Path.Combine(pdfDir, "render-index.json"), JsonSerializer.Serialize(rendered, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"[render-pdfs] rendered {rendered.Count} pages from {pdfFiles.Length} PDFs");
    return 0;
}
using var ctx = new PilotContext(repoRoot);
if (args.Contains("--apicheck"))
{
    using var probe = new HttpApi(ctx.ApiBase);
    var tok = probe.Login("admin", ctx.AdminPassword);
    Console.WriteLine($"[apicheck] token length={tok.Length}");
    var resp = probe.GetJson("/api/sales/history?page=1&pageSize=5");
    Console.WriteLine($"[apicheck] history status={resp.Status} len={resp.Text.Length}");
    return 0;
}
var resultsPath = Path.Combine(ctx.WpfArtifactsDir, "wpf-results.json");
var reports = new List<ScenarioReport>();
var scenarios = new PilotScenarios(ctx, only);

using var session = new WpfSession(ctx);
try
{
    session.Launch();
    Console.WriteLine("[pilot-wpf] app launched");
    session.Login("admin", ctx.AdminPassword);
    Console.WriteLine("[pilot-wpf] admin logged in");

    var selected = only.Equals("all", StringComparison.OrdinalIgnoreCase)
        ? new[] { "1.1" }
        : only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    foreach (var id in selected)
    {
        var report = new ScenarioReport { Id = id, Name = scenarios.NameFor(id) };
        var sw = Stopwatch.StartNew();
        try
        {
            scenarios.Run(id, session, report);
            report.Status = report.Assertions.Any(a => !a.Passed) ? "FAIL" : "PASS";
        }
        catch (Exception ex)
        {
            report.Status = "FAIL";
            report.Error = ex.ToString();
            report.Assertions.Add(new AssertionResult("scenario completed without exception", false, ex.Message));
            Console.WriteLine($"  [EXCEPTION] {ex}");
            try
            {
                var shot = Path.Combine(ctx.WpfArtifactsDir, $"fail-{id.Replace('.', '-')}.png");
                Uia.Screenshot(session.MainWindow!, shot);
                report.Evidence.Add(shot);
            }
            catch { }
        }
        finally
        {
            sw.Stop();
            report.DurationMs = sw.ElapsedMilliseconds;
        }
        Console.WriteLine($"[pilot-wpf] {id} => {report.Status} ({report.DurationMs} ms)");
        reports.Add(report);
        File.WriteAllText(resultsPath, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
    }
}
finally
{
    session.Dispose();
}

return reports.Any(r => r.Status != "PASS") ? 1 : 0;
