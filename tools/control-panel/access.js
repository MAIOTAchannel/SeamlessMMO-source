'use strict';

const crypto = require('node:crypto');
const https = require('node:https');

const DEFAULT_JWKS_CACHE_TTL_MS = 60 * 60 * 1000;
const DEFAULT_JWKS_REFRESH_COOLDOWN_MS = 30 * 1000;
const DEFAULT_JWKS_TIMEOUT_MS = 5000;
const DEFAULT_HEALTH_PATH = '/healthz';

function normalizeTeamDomain(raw) {
  if (typeof raw !== 'string' || !raw.trim()) {
    throw new Error('CP_CF_ACCESS_TEAM_DOMAIN is required.');
  }
  const trimmed = raw.trim().replace(/\/+$/, '');
  const withScheme = trimmed.includes('://') ? trimmed : `https://${trimmed}`;
  let parsed;
  try {
    parsed = new URL(withScheme);
  } catch {
    throw new Error('CP_CF_ACCESS_TEAM_DOMAIN must be a valid HTTPS domain.');
  }
  if (parsed.protocol !== 'https:' || parsed.username || parsed.password || parsed.pathname !== '/' || parsed.search || parsed.hash) {
    throw new Error('CP_CF_ACCESS_TEAM_DOMAIN must be an HTTPS origin without path or credentials.');
  }
  return parsed.hostname.toLowerCase();
}

function normalizePublicHost(raw) {
  if (typeof raw !== 'string' || !raw.trim()) {
    throw new Error('CP_PUBLIC_HOST is required.');
  }
  const trimmed = raw.trim().toLowerCase();
  if (trimmed.includes('://') || trimmed.includes('/') || trimmed.includes(',') || trimmed.includes('*') || /\s/.test(trimmed)) {
    throw new Error('CP_PUBLIC_HOST must be a bare host[:port] without scheme, path, or wildcard.');
  }
  let parsed;
  try {
    parsed = new URL(`https://${trimmed}`);
  } catch {
    throw new Error('CP_PUBLIC_HOST is not a valid hostname.');
  }
  if (parsed.username || parsed.password || parsed.pathname !== '/' || parsed.search || parsed.hash || !parsed.hostname) {
    throw new Error('CP_PUBLIC_HOST must be a bare host[:port].');
  }
  return parsed.port ? `${parsed.hostname.toLowerCase()}:${parsed.port}` : parsed.hostname.toLowerCase();
}

function parseAllowedEmails(raw) {
  if (typeof raw !== 'string' || !raw.trim()) {
    throw new Error('CP_CF_ACCESS_ALLOWED_EMAILS is required.');
  }
  const emails = raw
    .split(',')
    .map((item) => item.trim().toLowerCase())
    .filter(Boolean);
  if (emails.length === 0) {
    throw new Error('CP_CF_ACCESS_ALLOWED_EMAILS must contain at least one email address.');
  }
  for (const email of emails) {
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) {
      throw new Error(`Invalid email in CP_CF_ACCESS_ALLOWED_EMAILS: ${email}`);
    }
  }
  return new Set(emails);
}

function loadAccessConfig(env = process.env) {
  const teamDomain = normalizeTeamDomain(env.CP_CF_ACCESS_TEAM_DOMAIN);
  const aud = typeof env.CP_CF_ACCESS_AUD === 'string' ? env.CP_CF_ACCESS_AUD.trim() : '';
  if (!aud) {
    throw new Error('CP_CF_ACCESS_AUD is required.');
  }
  const publicHost = normalizePublicHost(env.CP_PUBLIC_HOST);
  const allowedEmails = parseAllowedEmails(env.CP_CF_ACCESS_ALLOWED_EMAILS);
  const healthPath = typeof env.CP_HEALTH_PATH === 'string' && env.CP_HEALTH_PATH.trim()
    ? env.CP_HEALTH_PATH.trim()
    : DEFAULT_HEALTH_PATH;

  return {
    teamDomain,
    issuer: `https://${teamDomain}`,
    jwksUrl: `https://${teamDomain}/cdn-cgi/access/certs`,
    aud,
    publicHost,
    allowedEmails,
    healthPath,
  };
}

function decodeBase64UrlJson(segment, label) {
  if (typeof segment !== 'string' || !/^[A-Za-z0-9_-]+$/.test(segment)) {
    throw new Error(`Invalid base64url encoding in JWT ${label}.`);
  }
  const text = Buffer.from(segment, 'base64url').toString('utf8');
  const parsed = JSON.parse(text);
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new Error(`JWT ${label} must be a JSON object.`);
  }
  return parsed;
}

function defaultFetchJwks(jwksUrl, timeoutMs = DEFAULT_JWKS_TIMEOUT_MS) {
  return new Promise((resolve, reject) => {
    const req = https.get(jwksUrl, { timeout: timeoutMs }, (res) => {
      if (res.statusCode !== 200) {
        res.resume();
        reject(new Error(`JWKS endpoint returned HTTP ${res.statusCode}.`));
        return;
      }
      const chunks = [];
      let total = 0;
      const maxBytes = 256 * 1024;
      res.on('data', (chunk) => {
        total += chunk.length;
        if (total > maxBytes) {
          req.destroy(new Error('JWKS response exceeded maximum size.'));
          return;
        }
        chunks.push(chunk);
      });
      res.on('end', () => {
        try {
          const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
          resolve(body);
        } catch (err) {
          reject(new Error(`Invalid JWKS JSON: ${err.message}`));
        }
      });
    });
    req.on('timeout', () => {
      req.destroy(new Error('JWKS request timed out.'));
    });
    req.on('error', (err) => {
      reject(err);
    });
  });
}

function verifyJwsSignature(alg, signingInput, signatureBytes, jwk) {
  const keyObject = crypto.createPublicKey({ key: jwk, format: 'jwk' });
  if (alg === 'RS256') {
    return crypto.verify('sha256', Buffer.from(signingInput, 'utf8'), keyObject, signatureBytes);
  }
  if (alg === 'ES256') {
    return crypto.verify(
      'sha256',
      Buffer.from(signingInput, 'utf8'),
      { key: keyObject, dsaEncoding: 'ieee-p1363' },
      signatureBytes
    );
  }
  return false;
}

function isExactPublicHost(hostHeader, publicHost) {
  if (typeof hostHeader !== 'string' || !hostHeader || hostHeader.includes(',')) {
    return false;
  }
  return hostHeader.trim().toLowerCase() === publicHost;
}

function isExactPublicOrigin(originHeader, publicHost, method) {
  const upperMethod = String(method || 'GET').toUpperCase();
  const isSafeMethod = upperMethod === 'GET' || upperMethod === 'HEAD';
  if (originHeader === undefined || originHeader === null || originHeader === '') {
    return isSafeMethod;
  }
  if (typeof originHeader !== 'string') {
    return false;
  }
  return originHeader.trim().toLowerCase() === `https://${publicHost}`;
}

function createAccessVerifier(config, options = {}) {
  if (!config || !config.teamDomain || !config.aud || !config.publicHost || !(config.allowedEmails instanceof Set) || config.allowedEmails.size === 0) {
    throw new Error('Invalid Access verifier configuration.');
  }

  const fetchJwks = options.fetchJwks || defaultFetchJwks;
  const nowMs = options.nowMs || (() => Date.now());
  const cacheTtlMs = options.cacheTtlMs ?? DEFAULT_JWKS_CACHE_TTL_MS;
  const refreshCooldownMs = options.refreshCooldownMs ?? DEFAULT_JWKS_REFRESH_COOLDOWN_MS;
  const clockSkewSeconds = options.clockSkewSeconds ?? 0;

  let cachedKeys = null;
  let cacheExpiresAtMs = 0;
  let lastFetchAttemptMs = 0;
  let lastFailureMs = null;
  let inflightFetch = null;

  async function loadKeys(forceRefresh = false) {
    const currentMs = nowMs();
    if (!forceRefresh && cachedKeys && currentMs < cacheExpiresAtMs) {
      return cachedKeys;
    }
    if (lastFailureMs !== null && currentMs - lastFailureMs < refreshCooldownMs) {
      throw new Error('JWKS fetch is in cooldown after recent failure.');
    }
    if (forceRefresh && cachedKeys && currentMs - lastFetchAttemptMs < refreshCooldownMs) {
      return cachedKeys;
    }
    if (inflightFetch) {
      return inflightFetch;
    }

    lastFetchAttemptMs = currentMs;
    inflightFetch = (async () => {
      try {
        const payload = await fetchJwks(config.jwksUrl);
        const keys = Array.isArray(payload?.keys) ? payload.keys : null;
        if (!keys || keys.length === 0) {
          throw new Error('JWKS payload did not contain any keys.');
        }
        cachedKeys = keys;
        cacheExpiresAtMs = nowMs() + cacheTtlMs;
        lastFailureMs = null;
        return cachedKeys;
      } catch (err) {
        lastFailureMs = nowMs();
        throw err;
      }
    })();

    try {
      return await inflightFetch;
    } finally {
      inflightFetch = null;
    }
  }

  async function verifyJwt(token) {
    if (typeof token !== 'string' || !token.trim()) {
      return { ok: false, statusCode: 401, code: 'MISSING_JWT', error: 'Missing Cf-Access-Jwt-Assertion header.' };
    }

    const parts = token.trim().split('.');
    if (parts.length !== 3) {
      return { ok: false, statusCode: 401, code: 'MALFORMED_JWT', error: 'Malformed JWT.' };
    }

    let header;
    let payload;
    let signatureBytes;
    try {
      header = decodeBase64UrlJson(parts[0], 'header');
      payload = decodeBase64UrlJson(parts[1], 'payload');
      if (!/^[A-Za-z0-9_-]+$/.test(parts[2])) {
        throw new Error('Invalid base64url signature.');
      }
      signatureBytes = Buffer.from(parts[2], 'base64url');
    } catch (err) {
      return { ok: false, statusCode: 401, code: 'MALFORMED_JWT', error: err.message };
    }

    if (header.alg !== 'RS256' && header.alg !== 'ES256') {
      return { ok: false, statusCode: 401, code: 'UNSUPPORTED_ALG', error: 'Unsupported JWT algorithm.' };
    }
    if (typeof header.kid !== 'string' || !header.kid) {
      return { ok: false, statusCode: 401, code: 'MISSING_KID', error: 'JWT header missing kid.' };
    }

    let keys;
    try {
      keys = await loadKeys(false);
    } catch {
      return { ok: false, statusCode: 503, code: 'JWKS_UNAVAILABLE', error: 'Unable to fetch Access public keys.' };
    }

    let jwk = keys.find((k) => k && k.kid === header.kid);
    if (!jwk) {
      try {
        keys = await loadKeys(true);
        jwk = keys.find((k) => k && k.kid === header.kid);
      } catch {
        return { ok: false, statusCode: 503, code: 'JWKS_UNAVAILABLE', error: 'Unable to refresh Access public keys.' };
      }
    }

    if (!jwk) {
      return { ok: false, statusCode: 401, code: 'UNKNOWN_KID', error: 'Signing key not found.' };
    }

    let signatureValid = false;
    try {
      signatureValid = verifyJwsSignature(header.alg, `${parts[0]}.${parts[1]}`, signatureBytes, jwk);
    } catch {
      signatureValid = false;
    }
    if (!signatureValid) {
      return { ok: false, statusCode: 401, code: 'INVALID_SIGNATURE', error: 'Invalid JWT signature.' };
    }

    if (payload.iss !== config.issuer) {
      return { ok: false, statusCode: 401, code: 'INVALID_ISS', error: 'Invalid JWT issuer.' };
    }

    const audMatches = Array.isArray(payload.aud)
      ? payload.aud.includes(config.aud)
      : payload.aud === config.aud;
    if (!audMatches) {
      return { ok: false, statusCode: 401, code: 'INVALID_AUD', error: 'Invalid JWT audience.' };
    }

    const nowSec = Math.floor(nowMs() / 1000);
    if (typeof payload.exp !== 'number' || !Number.isFinite(payload.exp)) {
      return { ok: false, statusCode: 401, code: 'MISSING_EXP', error: 'JWT missing exp claim.' };
    }
    if (nowSec >= payload.exp + clockSkewSeconds) {
      return { ok: false, statusCode: 401, code: 'TOKEN_EXPIRED', error: 'JWT has expired.' };
    }
    if (payload.nbf !== undefined) {
      if (typeof payload.nbf !== 'number' || !Number.isFinite(payload.nbf) || nowSec + clockSkewSeconds < payload.nbf) {
        return { ok: false, statusCode: 401, code: 'TOKEN_NOT_YET_VALID', error: 'JWT is not yet valid.' };
      }
    }

    const email = typeof payload.email === 'string' ? payload.email.trim().toLowerCase() : '';
    if (!email || !config.allowedEmails.has(email)) {
      return { ok: false, statusCode: 403, code: 'EMAIL_FORBIDDEN', error: 'Authenticated email is not in the allowlist.' };
    }

    return {
      ok: true,
      statusCode: 200,
      email,
      sub: typeof payload.sub === 'string' ? payload.sub : null,
    };
  }

  async function authorizeRequest(req) {
    const method = String(req?.method || 'GET').toUpperCase();
    const rawUrl = String(req?.url || '/');
    const pathname = rawUrl.split('?')[0];

    if (config.healthPath && pathname === config.healthPath && (method === 'GET' || method === 'HEAD')) {
      return { ok: true, statusCode: 200, isHealthCheck: true, email: null };
    }

    const headers = req?.headers || {};
    if (!isExactPublicHost(headers.host, config.publicHost)) {
      return { ok: false, statusCode: 403, code: 'INVALID_HOST', error: 'Host header mismatch.' };
    }
    if (!isExactPublicOrigin(headers.origin, config.publicHost, method)) {
      return { ok: false, statusCode: 403, code: 'INVALID_ORIGIN', error: 'Origin header mismatch.' };
    }

    const rawFetchSite = headers['sec-fetch-site'];
    if (Array.isArray(rawFetchSite)) {
      return { ok: false, statusCode: 403, code: 'UNTRUSTED_FETCH_SITE', error: 'Duplicate Sec-Fetch-Site header.' };
    }
    const fetchSite = typeof rawFetchSite === 'string' ? rawFetchSite.trim().toLowerCase() : '';
    // Access のログイン画面からの転送は cross-site の遷移になる。ページ本体（GET /）を開く
    // トップレベルの遷移だけ通し、API と埋め込み（iframe）は今までどおり拒否する。
    const isTopLevelPageNavigation = method === 'GET'
      && pathname === '/'
      && (fetchSite === 'cross-site' || fetchSite === 'same-site')
      && String(headers['sec-fetch-mode'] || '').trim().toLowerCase() === 'navigate'
      && String(headers['sec-fetch-dest'] || '').trim().toLowerCase() === 'document';
    if (fetchSite !== '' && fetchSite !== 'same-origin' && fetchSite !== 'none' && !isTopLevelPageNavigation) {
      return { ok: false, statusCode: 403, code: 'UNTRUSTED_FETCH_SITE', error: 'Untrusted Sec-Fetch-Site header.' };
    }

    const jwtHeader = headers['cf-access-jwt-assertion'];
    if (Array.isArray(jwtHeader)) {
      return { ok: false, statusCode: 401, code: 'MALFORMED_JWT', error: 'Duplicate Cf-Access-Jwt-Assertion header.' };
    }

    return verifyJwt(jwtHeader);
  }

  return {
    authorizeRequest,
    verifyJwt,
  };
}

module.exports = {
  createAccessVerifier,
  isExactPublicHost,
  isExactPublicOrigin,
  loadAccessConfig,
};
