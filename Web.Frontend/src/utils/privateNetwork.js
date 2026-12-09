/**
 * 15B/S6: única política de host LAN/Loopback del cliente Web, espejo de
 * Core/Helpers/PrivateNetworkAddress.cs para que Web y backend acepten la misma red.
 * Acepta loopback (127/8 e IPv6 ::1), mismo origen del documento, RFC 1918, link-local
 * 169.254/16 y las IPv4 mapeadas a IPv6 resueltas antes de clasificar.
 */
function parseIpv4Octets(host) {
  const match = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(host);
  if (!match) return null;
  const octets = match.slice(1).map(Number);
  return octets.some((octet) => octet > 255) ? null : octets;
}

/**
 * Resuelve `::ffff:a.b.c.d` y `::ffff:xxxx:xxxx` a sus cuatro octetos IPv4, igual que
 * IPAddress.MapToIPv4 en el backend; cualquier otro literal IPv6 devuelve null.
 */
function parseMappedIpv4(host) {
  const dotted = /^::ffff:(\d{1,3}(?:\.\d{1,3}){3})$/.exec(host);
  if (dotted) return parseIpv4Octets(dotted[1]);

  const hex = /^::ffff:([0-9a-f]{1,4}):([0-9a-f]{1,4})$/.exec(host);
  if (!hex) return null;

  const high = parseInt(hex[1], 16);
  const low = parseInt(hex[2], 16);
  return [high >> 8, high & 0xff, low >> 8, low & 0xff];
}

export function isPrivateOrLoopbackHost(hostname) {
  if (!hostname) return false;

  let h = String(hostname).toLowerCase();
  // URL.hostname conserva los corchetes en literales IPv6 (p. ej. "[::1]").
  if (h.startsWith('[') && h.endsWith(']')) h = h.slice(1, -1);
  if (!h) return false;

  if (h === 'localhost' || h === '::1') return true;

  if (typeof window !== 'undefined' && window.location?.hostname) {
    const originHost = String(window.location.hostname).toLowerCase().replace(/^\[|\]$/g, '');
    if (h === originHost) return true;
  }

  const octets = parseMappedIpv4(h) ?? parseIpv4Octets(h);
  if (!octets) return false;

  const [a, b] = octets;
  if (a === 127) return true;
  if (a === 10) return true;
  if (a === 172 && b >= 16 && b <= 31) return true;
  if (a === 192 && b === 168) return true;
  if (a === 169 && b === 254) return true;
  return false;
}
