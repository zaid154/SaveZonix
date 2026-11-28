const net = require('net');
const dns = require('dns').promises;

function ipv4ToInt(ip) {
  const parts = ip.split('.').map(Number);
  if (parts.length !== 4 || parts.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) {
    return null;
  }
  return ((parts[0] << 24) >>> 0) + (parts[1] << 16) + (parts[2] << 8) + parts[3];
}

function isPrivateOrReservedIpv4(ip) {
  const num = ipv4ToInt(ip);
  if (num === null) return true;

  const first = (num >>> 24) & 0xff;
  const second = (num >>> 16) & 0xff;

  if (first === 0) return true; // 0.0.0.0/8 ("this" network)
  if (first === 10) return true; // 10.0.0.0/8 RFC1918
  if (first === 100 && second >= 64 && second <= 127) return true; // 100.64.0.0/10 CGNAT
  if (first === 127) return true; // 127.0.0.0/8 loopback
  if (first === 169 && second === 254) return true; // 169.254.0.0/16 link-local / cloud metadata
  if (first === 172 && second >= 16 && second <= 31) return true; // 172.16.0.0/12 RFC1918
  if (first === 192 && second === 0 && ((num >>> 8) & 0xff) === 0) return true; // 192.0.0.0/24
  if (first === 192 && second === 0 && ((num >>> 8) & 0xff) === 2) return true; // TEST-NET-1
  if (first === 192 && second === 168) return true; // 192.168.0.0/16 RFC1918
  if (first === 198 && (second === 18 || second === 19)) return true; // benchmarking
  if (first >= 224) return true; // multicast & reserved 240.0.0.0/4

  return false;
}

function isPrivateOrReservedIp(ip) {
  if (!ip || typeof ip !== 'string') return true;
  const cleaned = ip.trim().toLowerCase().replace(/^\[|\]$/g, '');

  // Strip IPv6 zone ID if present (e.g. fe80::1%eth0)
  const zoneIdx = cleaned.indexOf('%');
  const bare = zoneIdx !== -1 ? cleaned.slice(0, zoneIdx) : cleaned;

  const ipType = net.isIP(bare);
  if (ipType === 4) {
    return isPrivateOrReservedIpv4(bare);
  }
  if (ipType === 6) {
    if (bare === '::' || bare === '::1') return true;
    if (bare.startsWith('::ffff:')) {
      const mappedV4 = bare.slice(7);
      if (net.isIP(mappedV4) === 4) {
        return isPrivateOrReservedIpv4(mappedV4);
      }
      return true;
    }
    // RFC4193 ULA (fc00::/7) and Link-Local (fe80::/10)
    const firstWord = bare.split(':')[0] || '';
    if (firstWord.startsWith('fc') || firstWord.startsWith('fd')) return true;
    if (firstWord.startsWith('fe8') || firstWord.startsWith('fe9') || firstWord.startsWith('fea') || firstWord.startsWith('feb')) return true;
    if (firstWord.startsWith('ff')) return true; // multicast
    return false;
  }

  return true;
}

function normalizeHostname(hostname) {
  return String(hostname || '')
    .trim()
    .toLowerCase()
    .replace(/\.+$/, '')
    .replace(/^\[|\]$/g, '');
}

/**
 * Exact hostname match or strict subdomain suffix check (prevents evilgooglevideo.com bypass).
 */
function isHostMatch(hostname, allowedHosts = []) {
  const normalized = normalizeHostname(hostname);
  if (!normalized || !Array.isArray(allowedHosts) || allowedHosts.length === 0) {
    return false;
  }
  return allowedHosts.some((rawAllowed) => {
    const allowed = normalizeHostname(rawAllowed);
    return normalized === allowed || normalized.endsWith(`.${allowed}`);
  });
}

function isBlockedHostname(hostname) {
  const h = normalizeHostname(hostname);
  if (!h) return true;
  if (h === 'localhost' || h.endsWith('.localhost') || h.endsWith('.local') || h.endsWith('.internal')) {
    return true;
  }
  if (net.isIP(h)) {
    return isPrivateOrReservedIp(h);
  }
  return false;
}

/**
 * Validate an external URL for scheme, lack of embedded credentials, host allowlist (optional),
 * and non-private DNS/IP targets.
 */
async function validateExternalUrl(rawUrl, { allowedHosts = null, resolveDns = false } = {}) {
  if (!rawUrl || typeof rawUrl !== 'string') {
    return { valid: false, error: 'URL is required' };
  }
  if (rawUrl.length > 4096) {
    return { valid: false, error: 'URL exceeds maximum permitted length' };
  }

  let parsed;
  try {
    parsed = new URL(rawUrl.trim());
  } catch {
    return { valid: false, error: 'Invalid URL format' };
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return { valid: false, error: 'Only HTTP and HTTPS protocols are allowed' };
  }

  if (parsed.username || parsed.password) {
    return { valid: false, error: 'Embedded URL credentials are not permitted' };
  }

  const hostname = normalizeHostname(parsed.hostname);
  if (isBlockedHostname(hostname)) {
    return { valid: false, error: 'Internal or reserved network hostnames are forbidden' };
  }

  if (Array.isArray(allowedHosts) && allowedHosts.length > 0 && !isHostMatch(hostname, allowedHosts)) {
    return { valid: false, error: 'Domain is not permitted for proxying' };
  }

  if (resolveDns && !net.isIP(hostname)) {
    try {
      const addresses = await dns.lookup(hostname, { all: true });
      if (!addresses || addresses.length === 0) {
        return { valid: false, error: 'Unable to resolve external hostname' };
      }
      for (const entry of addresses) {
        if (isPrivateOrReservedIp(entry.address)) {
          return { valid: false, error: 'Target hostname resolves to a private or reserved IP address' };
        }
      }
    } catch {
      return { valid: false, error: 'Hostname DNS resolution failed' };
    }
  }

  return { valid: true, url: parsed.toString(), parsed, hostname };
}

module.exports = {
  isPrivateOrReservedIp,
  isBlockedHostname,
  isHostMatch,
  normalizeHostname,
  validateExternalUrl
};
