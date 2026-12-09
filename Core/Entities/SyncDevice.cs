namespace Core.Entities;

public enum SyncDeviceStatus
{
    Active = 0,
    Revoked = 1
}

/// <summary>
/// Dispositivo vinculado al hub (PC secundaria o teléfono). El registro/vinculación inicial es
/// parte del handoff 05; aquí se persiste la identidad estable y el estado de revocación.
/// </summary>
public class SyncDevice
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    /// <summary>
    /// Huella informativa declarada por el cliente (handoff 05). No autentica ni bloquea
    /// re-vínculos: la autorización es el código y las credenciales del claim.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;

    public SyncDeviceStatus Status { get; set; } = SyncDeviceStatus.Active;

    /// <summary>Usuario dueño del dispositivo; el push/pull exige que coincida con el JWT.</summary>
    public int UserId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastSeenAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public int? RevokedByUserId { get; set; }
}
