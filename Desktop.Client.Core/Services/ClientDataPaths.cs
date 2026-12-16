using System;
using System.IO;
using Core.Logging;

namespace Desktop.Client.Services;

/// <summary>
/// #7: unifica los datos locales del cliente bajo %LOCALAPPDATA%\SolucionesPOS y migra una sola vez
/// los archivos legados de %LOCALAPPDATA%\ProyectoPOS.
/// </summary>
public static class ClientDataPaths
{
    public const string AppFolderName = "SolucionesPOS";
    public const string LegacyFolderName = "ProyectoPOS";

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppFolderName);

    public static string LegacyDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LegacyFolderName);

    public static string GetDefaultFilePath(string fileName) => Path.Combine(DataDirectory, fileName);

    public static string GetLegacyFilePath(string fileName) => Path.Combine(LegacyDirectory, fileName);

    /// <summary>
    /// Migra el archivo legado de la carpeta hermana ProyectoPOS hacia SolucionesPOS solo cuando el
    /// destino pertenece a una carpeta SolucionesPOS, el destino no existe y el legado sí existe.
    /// Nunca lanza: un fallo se registra como advertencia y el cliente sigue con valores por defecto.
    /// </summary>
    public static void MigrateLegacyFileIfNeeded(string targetFilePath, string legacyFileName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetFilePath) || string.IsNullOrWhiteSpace(legacyFileName))
            {
                return;
            }

            var fullTargetPath = Path.GetFullPath(targetFilePath);
            var targetDirectory = Path.GetDirectoryName(fullTargetPath);
            if (string.IsNullOrEmpty(targetDirectory) ||
                !string.Equals(Path.GetFileName(targetDirectory), AppFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (File.Exists(fullTargetPath))
            {
                return;
            }

            var parentDirectory = Path.GetDirectoryName(targetDirectory);
            if (string.IsNullOrEmpty(parentDirectory))
            {
                return;
            }

            var legacyFilePath = Path.Combine(parentDirectory, LegacyFolderName, legacyFileName);
            if (!File.Exists(legacyFilePath))
            {
                return;
            }

            Directory.CreateDirectory(targetDirectory);
            File.Move(legacyFilePath, fullTargetPath, overwrite: false);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning(
                $"[DATA] No se pudo migrar el archivo legado a SolucionesPOS ({targetFilePath}): {ex.Message}",
                nameof(ClientDataPaths));
        }
    }
}
