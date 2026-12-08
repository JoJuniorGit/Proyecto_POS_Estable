using Xunit;

namespace CommandCenter.Tests;

/// <summary>
/// Serializa los tests de UI WPF en hilo STA para evitar colisiones concurrentes al
/// instanciar <see cref="System.Windows.Application"/> y diccionarios de recursos compartidos.
/// </summary>
[CollectionDefinition("WpfUiSerial", DisableParallelization = true)]
public sealed class WpfUiSerialCollection
{
}
