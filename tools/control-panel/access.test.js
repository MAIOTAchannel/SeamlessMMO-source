'use strict';

const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const test = require('node:test');

const {
  createAccessVerifier,
  isExactPublicHost,
  isExactPublicOrigin,
  loadAccessConfig,
} = require('./access');

function createRsaKeyPair(kid = 'test-key-1') {
  const { publicKey, privateKey } = crypto.generateKeyPairSync('rsa', {
    modulusLength: 2048,
  });
  const jwk = publicKey.export({ format: 'jwk' });
  jwk.kid = kid;
  jwk.use = 'sig';
  jwk.alg = 'RS256';
  return { publicKey, privateKey, jwk };
}

function createEcKeyPair(kid = 'test-ec-1') {
  const { publicKey, privateKey } = crypto.generateKeyPairSync('ec', {
    namedCurve: 'prime256v1',
  });
  const jwk = publicKey.export({ format: 'jwk' });
  jwk.kid = kid;
  jwk.use = 'sig';
  jwk.alg = 'ES256';
  return { publicKey, privateKey, jwk };
}

function signJwt(payload, privateKey, { alg = 'RS256', kid = 'test-key-1' } = {}) {
  const headerB64 = Buffer.from(JSON.stringify({ alg, kid, typ: 'JWT' })).toString('base64url');
  const payloadB64 = Buffer.from(JSON.stringify(payload)).toString('base64url');
  const signingInput = `${headerB64}.${payloadB64}`;
  const signature = alg === 'ES256'
    ? crypto.sign('sha256', Buffer.from(signingInput, 'utf8'), { key: privateKey, dsaEncoding: 'ieee-p1363' })
    : crypto.sign('sha256', Buffer.from(signingInput, 'utf8'), privateKey);
  return `${signingInput}.${signature.toString('base64url')}`;
}

function makeBaseEnv(overrides = {}) {
  return {
    CP_CF_ACCESS_TEAM_DOMAIN: 'example-team.cloudflareaccess.com',
    CP_CF_ACCESS_AUD: 'aud-tag-123',
    CP_PUBLIC_HOST: 'panel.example.invalid',
    CP_CF_ACCESS_ALLOWED_EMAILS: 'operator@example.invalid',
    ...overrides,
  };
}

test('loadAccessConfig throws when any required setting is missing or invalid', () => {
  assert.throws(() => loadAccessConfig({}), /CP_CF_ACCESS_TEAM_DOMAIN/);
  assert.throws(
    () => loadAccessConfig(makeBaseEnv({ CP_CF_ACCESS_TEAM_DOMAIN: 'http://insecure.cloudflareaccess.com' })),
    /HTTPS/
  );
  assert.throws(() => loadAccessConfig(makeBaseEnv({ CP_CF_ACCESS_AUD: '' })), /CP_CF_ACCESS_AUD/);
  assert.throws(() => loadAccessConfig(makeBaseEnv({ CP_PUBLIC_HOST: '' })), /CP_PUBLIC_HOST/);
  assert.throws(
    () => loadAccessConfig(makeBaseEnv({ CP_PUBLIC_HOST: 'https://panel.example.invalid' })),
    /bare host/
  );
  assert.throws(() => loadAccessConfig(makeBaseEnv({ CP_CF_ACCESS_ALLOWED_EMAILS: '' })), /CP_CF_ACCESS_ALLOWED_EMAILS/);
  assert.throws(
    () => loadAccessConfig(makeBaseEnv({ CP_CF_ACCESS_ALLOWED_EMAILS: 'not-an-email' })),
    /Invalid email/
  );

  const cfg = loadAccessConfig(makeBaseEnv({ CP_CF_ACCESS_ALLOWED_EMAILS: ' Operator@Example.Invalid , second@example.invalid ' }));
  assert.equal(cfg.issuer, 'https://example-team.cloudflareaccess.com');
  assert.equal(cfg.publicHost, 'panel.example.invalid');
  assert.equal(cfg.allowedEmails.has('operator@example.invalid'), true);
  assert.equal(cfg.allowedEmails.has('second@example.invalid'), true);
});

test('authorizeRequest accepts valid RS256 and ES256 Cloudflare Access JWTs and allowlisted email', async () => {
  const rsa = createRsaKeyPair('rsa-1');
  const ec = createEcKeyPair('ec-1');
  const nowSec = 1_800_000_000;
  const config = loadAccessConfig(makeBaseEnv());
  const verifier = createAccessVerifier(config, {
    nowMs: () => nowSec * 1000,
    fetchJwks: async () => ({ keys: [rsa.jwk, ec.jwk] }),
  });

  const rsaJwt = signJwt(
    {
      iss: config.issuer,
      aud: [config.aud],
      exp: nowSec + 300,
      nbf: nowSec - 10,
      email: 'Operator@Example.Invalid',
      sub: 'user-1',
    },
    rsa.privateKey,
    { alg: 'RS256', kid: 'rsa-1' }
  );

  const getResult = await verifier.authorizeRequest({
    method: 'GET',
    url: '/api/status',
    headers: {
      host: 'panel.example.invalid',
      'cf-access-jwt-assertion': rsaJwt,
    },
  });
  assert.equal(getResult.ok, true);
  assert.equal(getResult.email, 'operator@example.invalid');

  const ecJwt = signJwt(
    {
      iss: config.issuer,
      aud: [config.aud],
      exp: nowSec + 300,
      email: 'operator@example.invalid',
    },
    ec.privateKey,
    { alg: 'ES256', kid: 'ec-1' }
  );

  const postResult = await verifier.authorizeRequest({
    method: 'POST',
    url: '/api/workloads/scale',
    headers: {
      host: 'panel.example.invalid',
      origin: 'https://panel.example.invalid',
      'sec-fetch-site': 'same-origin',
      'cf-access-jwt-assertion': ecJwt,
    },
  });
  assert.equal(postResult.ok, true);
  assert.equal(postResult.email, 'operator@example.invalid');
});

test('authorizeRequest rejects bad signature, wrong aud, wrong iss, expired, missing header, and non-allowlisted email', async () => {
  const rsa = createRsaKeyPair('rsa-1');
  const otherRsa = createRsaKeyPair('rsa-1');
  const nowSec = 1_800_000_000;
  const config = loadAccessConfig(makeBaseEnv());
  const verifier = createAccessVerifier(config, {
    nowMs: () => nowSec * 1000,
    fetchJwks: async () => ({ keys: [rsa.jwk] }),
  });

  const baseClaims = {
    iss: config.issuer,
    aud: [config.aud],
    exp: nowSec + 300,
    email: 'operator@example.invalid',
  };

  // 1. Missing header
  const missing = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid' },
  });
  assert.equal(missing.ok, false);
  assert.equal(missing.statusCode, 401);

  // 2. Invalid signature (signed with wrong private key)
  const badSigJwt = signJwt(baseClaims, otherRsa.privateKey, { kid: 'rsa-1' });
  const badSig = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': badSigJwt },
  });
  assert.equal(badSig.ok, false);
  assert.equal(badSig.statusCode, 401);
  assert.equal(badSig.code, 'INVALID_SIGNATURE');

  // 3. Wrong aud
  const badAudJwt = signJwt({ ...baseClaims, aud: ['wrong-aud'] }, rsa.privateKey, { kid: 'rsa-1' });
  const badAud = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': badAudJwt },
  });
  assert.equal(badAud.ok, false);
  assert.equal(badAud.statusCode, 401);
  assert.equal(badAud.code, 'INVALID_AUD');

  // 4. Wrong iss
  const badIssJwt = signJwt({ ...baseClaims, iss: 'https://other.cloudflareaccess.com' }, rsa.privateKey, { kid: 'rsa-1' });
  const badIss = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': badIssJwt },
  });
  assert.equal(badIss.ok, false);
  assert.equal(badIss.statusCode, 401);
  assert.equal(badIss.code, 'INVALID_ISS');

  // 5. Expired
  const expiredJwt = signJwt({ ...baseClaims, exp: nowSec - 1 }, rsa.privateKey, { kid: 'rsa-1' });
  const expired = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': expiredJwt },
  });
  assert.equal(expired.ok, false);
  assert.equal(expired.statusCode, 401);
  assert.equal(expired.code, 'TOKEN_EXPIRED');

  // 6. Email not in allowlist
  const forbiddenJwt = signJwt({ ...baseClaims, email: 'intruder@example.invalid' }, rsa.privateKey, { kid: 'rsa-1' });
  const forbidden = await verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': forbiddenJwt },
  });
  assert.equal(forbidden.ok, false);
  assert.equal(forbidden.statusCode, 403);
  assert.equal(forbidden.code, 'EMAIL_FORBIDDEN');
});

test('authorizeRequest enforces exact Host and Origin matching and allows healthz', async () => {
  const rsa = createRsaKeyPair('rsa-1');
  const nowSec = 1_800_000_000;
  const config = loadAccessConfig(makeBaseEnv());
  const verifier = createAccessVerifier(config, {
    nowMs: () => nowSec * 1000,
    fetchJwks: async () => ({ keys: [rsa.jwk] }),
  });
  const jwt = signJwt(
    { iss: config.issuer, aud: [config.aud], exp: nowSec + 300, email: 'operator@example.invalid' },
    rsa.privateKey,
    { kid: 'rsa-1' }
  );

  assert.equal(isExactPublicHost('panel.example.invalid', 'panel.example.invalid'), true);
  assert.equal(isExactPublicHost('127.0.0.1:8081', 'panel.example.invalid'), false);
  assert.equal(isExactPublicOrigin('https://panel.example.invalid', 'panel.example.invalid', 'POST'), true);
  assert.equal(isExactPublicOrigin(undefined, 'panel.example.invalid', 'POST'), false);
  assert.equal(isExactPublicOrigin('http://panel.example.invalid', 'panel.example.invalid', 'POST'), false);

  const badHost = await verifier.authorizeRequest({
    method: 'GET',
    url: '/api/status',
    headers: { host: 'evil.example.invalid', 'cf-access-jwt-assertion': jwt },
  });
  assert.equal(badHost.ok, false);
  assert.equal(badHost.statusCode, 403);

  const badOrigin = await verifier.authorizeRequest({
    method: 'POST',
    url: '/api/workloads/scale',
    headers: {
      host: 'panel.example.invalid',
      origin: 'https://grafana.example.invalid',
      'cf-access-jwt-assertion': jwt,
    },
  });
  assert.equal(badOrigin.ok, false);
  assert.equal(badOrigin.statusCode, 403);

  const health = await verifier.authorizeRequest({
    method: 'GET',
    url: '/healthz',
    headers: { host: '10.42.0.5:8081' },
  });
  assert.equal(health.ok, true);
  assert.equal(health.isHealthCheck, true);

  // Sec-Fetch-Site: allow omitted, same-origin, none; reject same-site and cross-site
  for (const allowedSite of [undefined, 'same-origin', 'none']) {
    const headers = { host: 'panel.example.invalid', 'cf-access-jwt-assertion': jwt };
    if (allowedSite !== undefined) headers['sec-fetch-site'] = allowedSite;
    const res = await verifier.authorizeRequest({ method: 'GET', url: '/api/status', headers });
    assert.equal(res.ok, true, `Expected Sec-Fetch-Site=${allowedSite} to be allowed`);
  }
  for (const rejectedSite of ['same-site', 'cross-site']) {
    const res = await verifier.authorizeRequest({
      method: 'GET',
      url: '/api/status',
      headers: {
        host: 'panel.example.invalid',
        'sec-fetch-site': rejectedSite,
        'cf-access-jwt-assertion': jwt,
      },
    });
    assert.equal(res.ok, false, `Expected Sec-Fetch-Site=${rejectedSite} to be rejected`);
    assert.equal(res.statusCode, 403);
    assert.equal(res.code, 'UNTRUSTED_FETCH_SITE');
  }

  // Access のログイン後の転送（トップレベルの遷移で GET /）だけは cross-site / same-site でも通す
  const navigation = (overrides = {}, request = {}) => verifier.authorizeRequest({
    method: 'GET',
    url: '/',
    ...request,
    headers: {
      host: 'panel.example.invalid',
      'sec-fetch-site': 'cross-site',
      'sec-fetch-mode': 'navigate',
      'sec-fetch-dest': 'document',
      'cf-access-jwt-assertion': jwt,
      ...overrides,
    },
  });
  for (const site of ['cross-site', 'same-site']) {
    const res = await navigation({ 'sec-fetch-site': site });
    assert.equal(res.ok, true, `Expected top-level navigation with Sec-Fetch-Site=${site} to be allowed`);
  }
  assert.equal((await navigation({}, { url: '/?from=login' })).ok, true);

  const noJwt = await navigation({ 'cf-access-jwt-assertion': undefined });
  assert.equal(noJwt.ok, false);
  assert.notEqual(noJwt.code, 'UNTRUSTED_FETCH_SITE');

  const stillRejected = [
    navigation({ 'sec-fetch-dest': 'iframe' }),
    navigation({ 'sec-fetch-dest': 'empty' }),
    navigation({ 'sec-fetch-mode': 'cors' }),
    navigation({ 'sec-fetch-mode': 'no-cors' }),
    navigation({ 'sec-fetch-mode': undefined, 'sec-fetch-dest': undefined }),
    navigation({}, { url: '/api/state' }),
    navigation({ origin: 'https://panel.example.invalid' }, { method: 'POST', url: '/' }),
    navigation({ origin: 'https://panel.example.invalid' }, { method: 'POST', url: '/api/refresh' }),
  ];
  for (const res of await Promise.all(stillRejected)) {
    assert.equal(res.ok, false);
    assert.equal(res.statusCode, 403);
    assert.equal(res.code, 'UNTRUSTED_FETCH_SITE');
  }
});

test('authorizeRequest returns 503 when JWKS cannot be fetched and applies cooldown before retrying', async () => {
  const rsa = createRsaKeyPair('rsa-1');
  let nowMsValue = 1_800_000_000_000;
  let fetchCount = 0;
  let shouldFail = true;
  const config = loadAccessConfig(makeBaseEnv());
  const verifier = createAccessVerifier(config, {
    nowMs: () => nowMsValue,
    refreshCooldownMs: 30_000,
    fetchJwks: async () => {
      fetchCount += 1;
      if (shouldFail) {
        throw new Error('ECONNREFUSED');
      }
      return { keys: [rsa.jwk] };
    },
  });

  const jwt = signJwt(
    { iss: config.issuer, aud: [config.aud], exp: 1_800_000_300, email: 'operator@example.invalid' },
    rsa.privateKey,
    { kid: 'rsa-1' }
  );

  // First attempt fails and triggers 1 fetch
  const res1 = await verifier.authorizeRequest({
    method: 'GET',
    url: '/api/status',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': jwt },
  });
  assert.equal(res1.ok, false);
  assert.equal(res1.statusCode, 503);
  assert.equal(res1.code, 'JWKS_UNAVAILABLE');
  assert.equal(fetchCount, 1);

  // Within cooldown (10s later): returns 503 without calling fetchJwks again
  nowMsValue += 10_000;
  const res2 = await verifier.authorizeRequest({
    method: 'GET',
    url: '/api/status',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': jwt },
  });
  assert.equal(res2.ok, false);
  assert.equal(res2.statusCode, 503);
  assert.equal(res2.code, 'JWKS_UNAVAILABLE');
  assert.equal(fetchCount, 1);

  // After cooldown (30s total): retries fetchJwks and succeeds
  nowMsValue += 20_000;
  shouldFail = false;
  const res3 = await verifier.authorizeRequest({
    method: 'GET',
    url: '/api/status',
    headers: { host: 'panel.example.invalid', 'cf-access-jwt-assertion': jwt },
  });
  assert.equal(res3.ok, true);
  assert.equal(fetchCount, 2);
});
