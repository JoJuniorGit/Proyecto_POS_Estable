using Xunit;

namespace CommandCenter.Tests;

/// <summary>
/// Serializa los tests de UI WPF en hilo STA para evitar colisiones concurrentes al
/// instanciar <see cref="System.Windows.Application"/> y diccionarios de recursos compartidos.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfUiSerialCollection
{
    public const string Name = "WpfUiSerial";
}
