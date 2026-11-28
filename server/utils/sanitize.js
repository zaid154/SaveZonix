const DANGEROUS_KEYS = new Set(['__proto__', 'constructor', 'prototype']);

/**
 * Escape RegExp special characters and cap input length to mitigate ReDoS attacks.
 */
function escapeRegex(value, maxLen = 100) {
  if (typeof value !== 'string') return '';
  const trimmed = value.trim().slice(0, maxLen);
  return trimmed.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/**
 * Recursively strip NoSQL operator keys (starting with `$` or containing `.`) and prototype pollution keys.
 */
function stripMongoOperators(input, depth = 0) {
  if (depth > 12 || input === null || input === undefined) {
    return input;
  }

  if (Array.isArray(input)) {
    return input.map((item) => stripMongoOperators(item, depth + 1));
  }

  if (typeof input === 'object' && !(input instanceof Date) && !Buffer.isBuffer(input)) {
    const clean = {};
    for (const [key, val] of Object.entries(input)) {
      if (DANGEROUS_KEYS.has(key) || key.startsWith('$') || key.includes('.')) {
        continue;
      }
      clean[key] = stripMongoOperators(val, depth + 1);
    }
    return clean;
  }

  return input;
}

/**
 * Express middleware that sanitizes req.body, req.query, and req.params against NoSQL operator injection.
 */
function sanitizeMongoInput(req, res, next) {
  try {
    if (req.body && typeof req.body === 'object' && !Buffer.isBuffer(req.body)) {
      req.body = stripMongoOperators(req.body);
    }
    if (req.query && typeof req.query === 'object') {
      req.query = stripMongoOperators(req.query);
    }
    if (req.params && typeof req.params === 'object') {
      req.params = stripMongoOperators(req.params);
    }
  } catch {
    // Do not fail request pipeline if express getter prevents assignment
  }
  next();
}

function escapeHtml(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

function escapeXml(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&apos;');
}

function sanitizeHttpUrl(rawUrl) {
  if (typeof rawUrl !== 'string') return '';
  try {
    const parsed = new URL(rawUrl.trim());
    if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
      return parsed.toString();
    }
  } catch {
    return '';
  }
  return '';
}

function sanitizeHeaderFilename(name, fallback = 'SaveZonix_Media.mp4') {
  const cleaned = String(name || '')
    .replace(/[\r\n\x00-\x1f\x7f"]/g, '')
    .replace(/[/\\;]+/g, '_')
    .trim()
    .slice(0, 180);
  return cleaned || fallback;
}

module.exports = {
  escapeRegex,
  stripMongoOperators,
  sanitizeMongoInput,
  escapeHtml,
  escapeXml,
  sanitizeHttpUrl,
  sanitizeHeaderFilename
};
