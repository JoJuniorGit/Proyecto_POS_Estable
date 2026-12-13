using Core.Interfaces;
using Tesseract;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CommandCenter.Tests")]

namespace Inventory.Module.Services.Ocr;

/// <summary>Ola 2 S1 (#6): el gate OCR sigue ocupado tras la espera acotada; el endpoint lo mapea a 503.</summary>
public sealed class OcrBusyException : Exception
{
    public OcrBusyException()
        : base("Servicio OCR ocupado, intente nuevamente.")
    {
    }

    public OcrBusyException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 8.147-T2/D1/D14: motor Tesseract 5 (spa+eng) detrás de <see cref="IOcrEngine"/>.
/// El datapath por defecto es <c>AppContext.BaseDirectory/tessdata</c> (tessdata vendido en
/// Backend.API/tessdata y copiado al output); se puede sobreescribir por constructor o por la
/// variable de entorno <c>TESSDATA_PREFIX</c>. La creación del engine es diferida: construir el
/// servicio no toca nativos y el primer reconocimiento falla con un mensaje claro si falta
/// tessdata. Tesseract no es thread-safe, por eso los reconocimientos se serializan.
/// </summary>
public sealed class TesseractOcrEngine : IOcrEngine, IDisposable
{
    public const string DefaultLanguages = "spa+eng";
    public const string DataPathEnvironmentVariable = "TESSDATA_PREFIX";

    private readonly string _dataPath;
    private readonly string _languages;
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly Lazy<TesseractEngine> _engine;
    private bool _disposed;

    public TesseractOcrEngine()
        : this(null)
    {
    }

    /// <param name="dataPath">Directorio tessdata; null resuelve TESSDATA_PREFIX o el base dir.</param>
    /// <param name="languages">Idiomas separados por '+'; null usa <see cref="DefaultLanguages"/>.</param>
    public TesseractOcrEngine(string? dataPath, string? languages = null)
    {
        _dataPath = ResolveDataPath(dataPath);
        _languages = string.IsNullOrWhiteSpace(languages) ? DefaultLanguages : languages;
        _engine = new Lazy<TesseractEngine>(CreateEngine, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Directorio tessdata efectivo (útil para diagnóstico/tests).</summary>
    public string DataPath => _dataPath;

    /// <summary>Seam interno para pruebas (InternalsVisibleTo): gate que serializa Tesseract.</summary>
    internal SemaphoreSlim ProcessGate => _processGate;

    /// <summary>Espera acotada al gate en producción (30 s); acortable solo desde tests vía seam interno.</summary>
    internal TimeSpan ProcessGateWaitTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public async Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // 8.202-H4 (S9): la espera del gate es asíncrona (no bloquea un hilo del pool) y el
        // trabajo CPU-bound de Tesseract sigue aislado en Task.Run.
        // Ola 2 S1 (#6): espera acotada (30 s en producción); saturado → OcrBusyException (503).
        // La cancelación sigue surfaced como OperationCanceledException desde WaitAsync.
        bool acquired = await _processGate.WaitAsync(ProcessGateWaitTimeout, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            throw new OcrBusyException();
        }

        try
        {
            return await Task.Run(() => RecognizeCore(image, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                _processGate.Release();
            }
        }
    }

    private OcrPage RecognizeCore(OcrImage image, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using var pix = Pix.LoadFromMemory(image.EncodedBytes);
        using var page = _engine.Value.Process(pix);
        using var iterator = page.GetIterator();
        var words = new List<OcrWord>();

        iterator.Begin();
        do
        {
            if (!iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var bounds))
            {
                continue;
            }

            var text = iterator.GetText(PageIteratorLevel.Word);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var confidence = Math.Clamp(iterator.GetConfidence(PageIteratorLevel.Word), 0f, 100f);
            words.Add(new OcrWord(
                text.Trim(),
                bounds.X1,
                bounds.Y1,
                bounds.Width,
                bounds.Height,
                confidence));
        }
        while (iterator.Next(PageIteratorLevel.Word));

        return new OcrPage(words);
    }

    private TesseractEngine CreateEngine()
    {
        if (!Directory.Exists(_dataPath))
        {
            throw new InvalidOperationException(
                $"No se encontró el directorio tessdata en '{_dataPath}'. Verifique el despliegue de " +
                "Backend.API/tessdata o configure TESSDATA_PREFIX.");
        }

        return new TesseractEngine(_dataPath, _languages, EngineMode.Default);
    }

    private static string ResolveDataPath(string? explicitDataPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitDataPath))
        {
            return Path.GetFullPath(explicitDataPath);
        }

        var fromEnvironment = Environment.GetEnvironmentVariable(DataPathEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        return Path.Combine(AppContext.BaseDirectory, "tessdata");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _processGate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_engine.IsValueCreated)
            {
                _engine.Value.Dispose();
            }
        }
        finally
        {
            _processGate.Release();
            _processGate.Dispose();
        }
    }
}
