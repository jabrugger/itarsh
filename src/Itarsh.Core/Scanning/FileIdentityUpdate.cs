namespace Itarsh.Core.Scanning;

/// <summary>
/// Identidad de archivo y volumen capturada sin cambiar ruta ni contenido.
/// </summary>
public sealed record FileIdentityUpdate(Guid Id, string Identity);
