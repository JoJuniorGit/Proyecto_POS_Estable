using System;

namespace CommandCenter.Wpf.E2ETests.Fixtures;

public enum FullStackGatingDecision
{
    Proceed,
    Unavailable
}

/// <summary>
/// Política de gating del harness full-stack (pura y testeable): con la variable de conexión
/// presente se procede; ausente en local se retorna en silencio; ausente con marcador de CI se
/// falla cerrado para que una mala configuración del pipeline nunca pase como verde.
/// </summary>
public static class FullStackGating
{
    public const string ConnectionStringEnvironmentVariable = "E2E_POSTGRES_CONNECTION";
    public const string GitHubActionsEnvironmentVariable = "GITHUB_ACTIONS";

    public static FullStackGatingDecision Evaluate(string? connectionString, string? gitHubActions)
    {
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            return FullStackGatingDecision.Proceed;
        }

        if (string.Equals(gitHubActions?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{ConnectionStringEnvironmentVariable} no está definida y el entorno es CI ({GitHubActionsEnvironmentVariable}=true). " +
                "El harness full-stack falla cerrado: configure la variable con la cadena de conexión PostgreSQL base " +
                "(Host/Port/Username/Password); el fixture deriva de ahí la base aislada pos_e2e_<run>.");
        }

        return FullStackGatingDecision.Unavailable;
    }
}
