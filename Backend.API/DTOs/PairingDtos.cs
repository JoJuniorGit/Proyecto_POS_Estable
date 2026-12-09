using Core.DTOs;

namespace Backend.API.DTOs;

public class ClaimPairingRequest
{
    /// <summary>Secreto largo del QR (compatibilidad).</summary>
    public string? Token { get; set; }

    /// <summary>Handoff 05: código legible de 8 caracteres que resuelve al mismo secreto.</summary>
    public string? Code { get; set; }

    public string? DeviceName { get; set; }

    public string? Platform { get; set; }

    /// <summary>Huella informativa del cliente; no autentica.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Credenciales del usuario que queda como dueño del dispositivo.</summary>
    public string? Cedula { get; set; }

    public string? Password { get; set; }
}

public class PairingClaimResponse
{
    public string Status { get; set; } = "ok";

    public bool Paired { get; set; } = true;

    public Guid DeviceId { get; set; }

    public SyncDeviceDto Device { get; set; } = new();
}
