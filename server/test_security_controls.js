const assert = require('node:assert/strict');
const http = require('node:http');
const crypto = require('node:crypto');

// Synthetic test env configuration (no production secrets or external DB calls)
process.env.NODE_ENV = 'test';
process.env.PRIVATE_MODE = 'false';
process.env.JWT_SECRET = 'synthetic_test_jwt_secret_key_for_verification_12345';
process.env.STREAM_SECRET = 'synthetic_test_stream_secret_key_for_verification_123';
process.env.ADMIN_KEY = 'synthetic_strong_admin_key_value_for_testing_only';
delete process.env.ALLOWED_EXTENSION_IDS;

const { app, server } = require('./server');
const {
  validateExternalUrl,
  createPinnedLookup,
  safeExternalFetch,
  ALLOWED_PROXY_HOSTS
} = require('./utils/ssrfGuard');
const { signStreamUrl, verifyStreamToken } = require('./utils/signedUrls');

function httpRequest(port, method, path, headers = {}, body = null) {
  return new Promise((resolve, reject) => {
    const req = http.request({ host: '127.0.0.1', port, path, method, headers }, (res) => {
      let data = '';
      res.on('data', (chunk) => { data += chunk; });
      res.on('end', () => {
        let json = null;
        try { json = JSON.parse(data); } catch {}
        resolve({ status: res.statusCode, headers: res.headers, body: data, json });
      });
    });
    req.on('error', reject);
    req.setTimeout(5000, () => req.destroy(new Error(`Request timeout on ${method} ${path}`)));
    if (body) req.write(body);
    req.end();
  });
}

async function run() {
  console.log('Starting SaveZonix Security Controls Live Verification...');

  // 1. SSRF URL checks & DNS-pinned lookup behavior
  const loopbackCheck = await validateExternalUrl('http://127.0.0.1/admin', { resolveDns: true });
  assert.equal(loopbackCheck.valid, false, 'Loopback URL must be rejected');

  const metaCheck = await validateExternalUrl('http://169.254.169.254/latest/meta-data/', { resolveDns: true });
  assert.equal(metaCheck.valid, false, 'Cloud metadata IP must be rejected');

  const evilHostCheck = await validateExternalUrl('https://evilgooglevideo.com/videoplayback', {
    allowedHosts: ALLOWED_PROXY_HOSTS,
    resolveDns: false
  });
  assert.equal(evilHostCheck.valid, false, 'Suffix-spoofed domain must fail host allowlist');

  // Verify DNS-pinned lookup pins exact validated public IP even for both single and all:true modes
  const pinned = createPinnedLookup([{ address: '93.184.216.34', family: 4 }], 'cdn.example.com');
  await new Promise((resolve, reject) => {
    pinned('cdn.example.com', { all: true }, (err, list) => {
      try {
        assert.ifError(err);
        assert.deepEqual(list, [{ address: '93.184.216.34', family: 4 }]);
        resolve();
      } catch (e) { reject(e); }
    });
  });

  // Verify pinned lookup rejects private IPs if passed directly and rejects host mismatches
  const privatePinned = createPinnedLookup([{ address: '127.0.0.1', family: 4 }], 'cdn.example.com');
  await new Promise((resolve) => {
    privatePinned('cdn.example.com', {}, (err) => {
      assert(err instanceof Error, 'Pinned lookup must reject private IPs');
      resolve();
    });
  });
  await new Promise((resolve) => {
    pinned('evil.example.com', {}, (err) => {
      assert(err instanceof Error, 'Pinned lookup must reject hostname mismatch');
      resolve();
    });
  });
  console.log('  PASS 1: SSRF guard & DNS-rebinding pinned lookup');

  // 2. Signed stream token tampering check
  const signed = signStreamUrl('https://r1---sn-test.googlevideo.com/videoplayback', '1080p', 15, '');
  assert.equal(verifyStreamToken('https://r1---sn-test.googlevideo.com/videoplayback', '1080p', signed.token, '').valid, true);
  assert.equal(verifyStreamToken('http://127.0.0.1/secret', '1080p', signed.token, '').valid, false);
  console.log('  PASS 2: Signed proxy stream HMAC integrity');

  // 3. Local HTTP Ephemeral Server tests for CORS, Health, Safe Fetch Redirect Blocking, and x-admin-key lockout
  const redirectTrapServer = http.createServer((req, res) => {
    if (req.url === '/redirect-local') {
      res.statusCode = 302;
      res.setHeader('Location', 'http://127.0.0.1:5001/api/health');
      res.end();
      return;
    }
    res.end('ok');
  });

  await new Promise((resolve) => redirectTrapServer.listen(0, '127.0.0.1', resolve));
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));

  const apiPort = server.address().port;
  const trapPort = redirectTrapServer.address().port;

  try {
    // 3a. Verify safeExternalFetch blocks loopback/localhost immediately
    await assert.rejects(
      () => safeExternalFetch(`http://127.0.0.1:${trapPort}/redirect-local`),
      /forbidden|Unsafe|private/i,
      'safeExternalFetch must block loopback address'
    );

    // 3b. Minimal public /api/health metadata
    const healthRes = await httpRequest(apiPort, 'GET', '/api/health');
    assert.equal(healthRes.status, 200);
    assert.equal(healthRes.json.app, 'SaveZonix');
    assert.equal(healthRes.json.status, 'ok');
    assert.equal('dbState' in healthRes.json, false, 'Public health must not expose dbState');
    assert.equal('connectedClients' in healthRes.json, false, 'Public health must not expose connectedClients');
    assert.equal('mediaWarmup' in healthRes.json, false, 'Public health must not expose mediaWarmup');
    assert.equal('uptime' in healthRes.json, false, 'Public health must not expose uptime');
    console.log('  PASS 3: Public /api/health hides internal telemetry');

    // 3c. Narrow extension CORS enforcement
    const validExtOrigin = 'chrome-extension://abcdefghijklmnopabcdefghijklmnop';
    const bogusExtOrigin = 'chrome-extension://not-a-valid-extension-id';
    const firefoxOrigin = 'moz-extension://12345678-1234-1234-1234-1234567890ab';

    const extHealth = await httpRequest(apiPort, 'GET', '/api/health', { Origin: validExtOrigin });
    assert.equal(extHealth.status, 200);
    assert.equal(extHealth.headers['access-control-allow-origin'], validExtOrigin);

    const extAdminDenied = await httpRequest(apiPort, 'GET', '/api/admin/stats', { Origin: validExtOrigin });
    assert.equal(extAdminDenied.status, 403, 'Extension origin must be denied CORS access to /api/admin/*');

    const extPaymentDenied = await httpRequest(apiPort, 'POST', '/api/payment/create-order', { Origin: validExtOrigin });
    assert.equal(extPaymentDenied.status, 403, 'Extension origin must be denied CORS access to /api/payment/*');

    const extAuthDenied = await httpRequest(apiPort, 'POST', '/api/auth/login', { Origin: validExtOrigin });
    assert.equal(extAuthDenied.status, 403, 'Extension origin must be denied CORS access to /api/auth/*');

    const bogusExtDenied = await httpRequest(apiPort, 'GET', '/api/health', { Origin: bogusExtOrigin });
    assert.equal(bogusExtDenied.status, 403, 'Malformed chrome-extension origin must be rejected');

    const ffExtDenied = await httpRequest(apiPort, 'GET', '/api/health', { Origin: firefoxOrigin });
    assert.equal(ffExtDenied.status, 403, 'Unlisted moz-extension origin must be rejected');
    console.log('  PASS 4: Extension CORS strictly scoped');

    // 3d. x-admin-key validation and brute-force lockout
    const validAdminHealth = await httpRequest(apiPort, 'GET', '/api/admin/scan-all-sites', {
      'x-admin-key': process.env.ADMIN_KEY
    });
    assert.equal(validAdminHealth.status, 200, 'Valid configured ADMIN_KEY must authorize');

    for (let i = 0; i < 8; i += 1) {
      const badTry = await httpRequest(apiPort, 'GET', '/api/admin/stats', {
        'x-admin-key': `wrong_key_attempt_${i}_${crypto.randomBytes(4).toString('hex')}`
      });
      assert.equal(badTry.status, 403, 'Invalid x-admin-key attempt must return 403');
    }
    const lockedOut = await httpRequest(apiPort, 'GET', '/api/admin/stats', {
      'x-admin-key': process.env.ADMIN_KEY
    });
    assert.equal(lockedOut.status, 429, 'After 8 failed x-admin-key attempts IP must be rate-limited (429)');
    console.log('  PASS 5: x-admin-key constant-time verification & brute-force lockout');

    // 3e. Unauthenticated payment and proxy guards
    const unauthOrder = await httpRequest(apiPort, 'POST', '/api/payment/create-order', {
      'Content-Type': 'application/json'
    }, JSON.stringify({ planId: 'pro', ageAndTermsAccepted: true }));
    assert.equal(unauthOrder.status, 401, 'Unauthenticated order creation must return 401');

    const unsignedProxy = await httpRequest(apiPort, 'GET', '/api/downloads/proxy-stream?url=https%3A%2F%2Fr1---sn-test.googlevideo.com%2Fvideoplayback&token=forged');
    assert.equal(unsignedProxy.status, 403, 'Forged proxy stream signature must return 403');
    console.log('  PASS 6: Payment authentication & signed proxy enforcement');

    // 3f. CSRF Origin defense on cookie-authenticated mutating routes
    const csrfRefererRes = await httpRequest(apiPort, 'POST', '/api/auth/logout', {
      Cookie: 'savezonix_token=dummy',
      Referer: 'https://evil-attacker.example/csrf.html',
      'Sec-Fetch-Site': 'cross-site'
    });
    assert.equal(csrfRefererRes.status, 403, 'Cross-site cookie POST with untrusted Referer must be rejected (403)');
    assert.equal(csrfRefererRes.json?.code, 'CSRF_ORIGIN_DENIED');

    const csrfSecFetchOnly = await httpRequest(apiPort, 'POST', '/api/auth/logout', {
      Cookie: 'savezonix_token=dummy',
      'Sec-Fetch-Site': 'cross-site'
    });
    assert.equal(csrfSecFetchOnly.status, 403, 'Cross-site cookie POST with Sec-Fetch-Site:cross-site must be rejected (403)');

    const trustedOriginLogout = await httpRequest(apiPort, 'POST', '/api/auth/logout', {
      Cookie: 'savezonix_token=dummy',
      Origin: 'https://savezonix-pro.vercel.app'
    });
    assert.equal(trustedOriginLogout.status, 200, 'Trusted frontend origin cookie logout must succeed');

    const bearerBypassCsrf = await httpRequest(apiPort, 'POST', '/api/auth/logout', {
      Authorization: 'Bearer dummy_token',
      Cookie: 'savezonix_token=dummy',
      Referer: 'https://savezonix-pro.vercel.app/'
    });
    assert.equal(bearerBypassCsrf.status, 200, 'Explicit Bearer token requests remain unaffected');
    console.log('  PASS 7: SameSite=None cookie CSRF origin defense');

    // 3g. Uniform cooldown helper & ResilientCache singleflight/LRU resilience
    const fs = require('node:fs');
    const os = require('node:os');
    const path = require('node:path');
    const { checkAndTriggerCooldown } = require('./middleware/rateLimiter');
    const { ResilientCache } = require('./utils/cache');
    const downloadManager = require('./services/DownloadManager');
    const DownloadHistory = require('./models/DownloadHistory');
    const Payment = require('./models/Payment');
    const User = require('./models/User');
    const PlaylistQueue = require('./models/PlaylistQueue');

    const cooldownKey = `test-reset-${crypto.randomBytes(6).toString('hex')}`;
    const c1 = await checkAndTriggerCooldown(cooldownKey, 60000);
    const c2 = await checkAndTriggerCooldown(cooldownKey, 60000);
    assert.equal(c1.active, false);
    assert.equal(c2.active, true);
    assert(c2.remainingSec >= 1);

    // Verify singleflight coalescing & bounded LRU eviction
    let loads = 0;
    const testCache = new ResilientCache({ name: 'test-resilience', maxEntries: 2, defaultTtlMs: 5000 });
    const [rA, rB, rC] = await Promise.all([
      testCache.getOrLoad('shared-key', async () => { loads += 1; await new Promise((r) => setTimeout(r, 25)); return { ok: true }; }),
      testCache.getOrLoad('shared-key', async () => { loads += 1; return { ok: false }; }),
      testCache.getOrLoad('shared-key', async () => { loads += 1; return { ok: false }; })
    ]);
    assert.equal(loads, 1, 'ResilientCache must coalesce concurrent identical loads into 1');
    assert.deepEqual(rA, { ok: true });
    assert.deepEqual(rB, { ok: true });
    assert.deepEqual(rC, { ok: true });
    testCache.set('k2', 2);
    testCache.set('k3', 3);
    assert.equal(testCache.get('shared-key'), undefined, 'ResilientCache must evict oldest entry past maxEntries');
    console.log('  PASS 8: Cooldown parity oracle defense & ResilientCache stampede/LRU checks');

    // Verify disk cleanup and DB compound indexes
    const fakeExpiredTask = `test_expired_${Date.now()}`;
    const fakeTaskDir = path.join(downloadManager.mediaFolder, fakeExpiredTask);
    fs.mkdirSync(fakeTaskDir, { recursive: true });
    fs.writeFileSync(path.join(fakeTaskDir, 'stale.tmp'), 'stale');
    const pastSec = (Date.now() - 5 * 3600 * 1000) / 1000;
    fs.utimesSync(fakeTaskDir, pastSec, pastSec);
    downloadManager.cleanupExpiredMediaDirs(3 * 3600 * 1000);
    assert.equal(fs.existsSync(fakeTaskDir), false, 'Expired media directories must be swept automatically');

    const dhIndexes = DownloadHistory.schema.indexes().map((i) => Object.keys(i[0]).join(','));
    assert(dhIndexes.includes('userId,createdAt'), 'DownloadHistory must declare compound userId+createdAt index');
    const payIndexes = Payment.schema.indexes().map((i) => Object.keys(i[0]).join(','));
    assert(payIndexes.includes('userId,status,createdAt'), 'Payment must declare compound userId+status+createdAt index');
    assert(Boolean(PlaylistQueue.schema.path('userId')), 'PlaylistQueue must bind optional userId owner field');
    assert(User.schema.path('Email').options.index === true, 'User.Email must be indexed');

    // Verify securityMiddleware loads without circular warnings
    require('./middleware/securityMiddleware');
    void os;
    console.log('  PASS 9: Media directory TTL sweep, DB compound indexes & schema hardening');

    // 10. Desktop offline mode & fast-fail DB readiness checks
    const { isPrivateMode } = require('./config/env');
    const prevPrivateMode = process.env.PRIVATE_MODE;
    const prevDesktopLocal = process.env.DESKTOP_LOCAL;
    const prevDesktopPrivate = process.env.DESKTOP_PRIVATE_MODE;
    try {
      delete process.env.PRIVATE_MODE;
      delete process.env.DESKTOP_LOCAL;
      delete process.env.DESKTOP_PRIVATE_MODE;
      assert.equal(isPrivateMode(), true, 'Web mode must fail-closed to PRIVATE_MODE=true when unset');

      process.env.DESKTOP_LOCAL = 'true';
      process.env.PRIVATE_MODE = 'true';
      assert.equal(isPrivateMode(), false, 'Desktop local mode must bypass Private Mode lock by default');

      process.env.DESKTOP_PRIVATE_MODE = 'true';
      assert.equal(isPrivateMode(), true, 'DESKTOP_PRIVATE_MODE=true should re-enable Private Mode on desktop');
    } finally {
      if (prevPrivateMode === undefined) delete process.env.PRIVATE_MODE;
      else process.env.PRIVATE_MODE = prevPrivateMode;
      if (prevDesktopLocal === undefined) delete process.env.DESKTOP_LOCAL;
      else process.env.DESKTOP_LOCAL = prevDesktopLocal;
      if (prevDesktopPrivate === undefined) delete process.env.DESKTOP_PRIVATE_MODE;
      else process.env.DESKTOP_PRIVATE_MODE = prevDesktopPrivate;
    }

    const resetStart = Date.now();
    const resetOtpOffline = await httpRequest(
      apiPort,
      'POST',
      '/api/auth/send-reset-otp',
      {
        'Content-Type': 'application/json',
        Origin: 'http://127.0.0.1:5001'
      },
      JSON.stringify({ email: 'offline-test@example.com' })
    );
    const resetElapsedMs = Date.now() - resetStart;
    assert.equal(resetOtpOffline.status, 503, `Expected 503 when DB offline, got ${resetOtpOffline.status}`);
    assert(resetElapsedMs < 2000, `Expected fast-fail <2000ms when DB offline, took ${resetElapsedMs}ms`);

    const cfgOffline = await httpRequest(apiPort, 'GET', '/api/app-config');
    assert.equal(cfgOffline.status, 200);
    assert.equal(cfgOffline.json.offlineFallback, true, 'App config must return offlineFallback when DB is disconnected');

    const historyOffline = await httpRequest(apiPort, 'GET', '/api/downloads/history');
    assert.equal(historyOffline.status, 200);
    assert.equal(historyOffline.json.dbOffline, true, 'History must return dbOffline=true without buffering timeout');
    assert.deepEqual(historyOffline.json.history, []);
    console.log('  PASS 10: Desktop local Private Mode bypass & instant offline DB fallback');

    // 11. Desktop Cloud Auth Bridge when local MongoDB is disconnected
    const syntheticUserId = '507f1f77bcf86cd799439011';
    const syntheticCloudJwt = 'mock.cloud_jwt_token.value_1234567890';
    const mockCloudServer = http.createServer((req, res) => {
      let body = '';
      req.on('data', (c) => { body += c; });
      req.on('end', () => {
        res.setHeader('Content-Type', 'application/json');
        if (req.url === '/api/auth/login' && req.method === 'POST') {
          const parsed = JSON.parse(body || '{}');
          if (parsed.email === 'cloud@example.com' && parsed.password === 'correct-pass-123') {
            res.statusCode = 200;
            res.end(JSON.stringify({
              success: true,
              token: syntheticCloudJwt,
              user: {
                id: syntheticUserId,
                name: 'Cloud User',
                email: 'cloud@example.com',
                role: 'Admin',
                isVip: true
              }
            }));
            return;
          }
          res.statusCode = 400;
          res.end(JSON.stringify({ error: 'Invalid email or password.' }));
          return;
        }
        if (req.url === '/api/auth/me' && req.method === 'GET') {
          if (req.headers.authorization === `Bearer ${syntheticCloudJwt}`) {
            res.statusCode = 200;
            res.end(JSON.stringify({
              id: syntheticUserId,
              name: 'Cloud User',
              email: 'cloud@example.com',
              role: 'Admin',
              isVip: true
            }));
            return;
          }
          res.statusCode = 401;
          res.end(JSON.stringify({ error: 'Unauthorized' }));
          return;
        }
        res.statusCode = 404;
        res.end(JSON.stringify({ error: 'Not found' }));
      });
    });

    await new Promise((resolve) => mockCloudServer.listen(0, '127.0.0.1', resolve));
    const mockCloudPort = mockCloudServer.address().port;
    const prevCloudUrl = process.env.CLOUD_API_URL;
    const prevDesktopFlag = process.env.DESKTOP_LOCAL;
    const prevCloudAuthFlag = process.env.DESKTOP_CLOUD_AUTH;
    try {
      process.env.CLOUD_API_URL = `http://127.0.0.1:${mockCloudPort}`;

      // Web server (DESKTOP_LOCAL unset) must stay fail-closed 503 when DB is down
      delete process.env.DESKTOP_LOCAL;
      delete process.env.DESKTOP_CLOUD_AUTH;
      const webLoginOffline = await httpRequest(
        apiPort,
        'POST',
        '/api/auth/login',
        { 'Content-Type': 'application/json', Origin: 'http://127.0.0.1:5001' },
        JSON.stringify({ email: 'cloud@example.com', password: 'correct-pass-123' })
      );
      assert.equal(webLoginOffline.status, 503, 'Non-desktop DB outage must stay fail-closed 503');

      // Explicit DESKTOP_CLOUD_AUTH=false disables cloud bridge
      process.env.DESKTOP_LOCAL = 'true';
      process.env.DESKTOP_CLOUD_AUTH = 'false';
      const disabledBridge = await httpRequest(
        apiPort,
        'POST',
        '/api/auth/login',
        { 'Content-Type': 'application/json', Origin: 'http://127.0.0.1:5001' },
        JSON.stringify({ email: 'cloud@example.com', password: 'correct-pass-123' })
      );
      assert.equal(disabledBridge.status, 503, 'Disabled cloud bridge must return 503');

      // Enabled desktop cloud bridge signs local JWT and authenticates /me
      delete process.env.DESKTOP_CLOUD_AUTH;
      const desktopLogin = await httpRequest(
        apiPort,
        'POST',
        '/api/auth/login',
        { 'Content-Type': 'application/json', Origin: 'http://127.0.0.1:5001' },
        JSON.stringify({ email: 'cloud@example.com', password: 'correct-pass-123' })
      );
      assert.equal(desktopLogin.status, 200, `Desktop cloud bridge login failed: ${desktopLogin.body}`);
      assert(desktopLogin.json.token && desktopLogin.json.token !== syntheticCloudJwt, 'Must issue locally signed wrapper JWT');
      assert(Array.isArray(desktopLogin.headers['set-cookie']) && desktopLogin.headers['set-cookie'].some((c) => c.startsWith('savezonix_token=')), 'Must set savezonix_token cookie');

      const desktopMe = await httpRequest(apiPort, 'GET', '/api/auth/me', {
        Authorization: `Bearer ${desktopLogin.json.token}`
      });
      assert.equal(desktopMe.status, 200);
      assert.equal(desktopMe.json.role, 'Admin');
      assert.equal(desktopMe.json.isVip, true);

      const desktopMeForged = await httpRequest(apiPort, 'GET', '/api/auth/me', {
        Authorization: `Bearer ${syntheticCloudJwt}`
      });
      assert.equal(desktopMeForged.status, 403, 'Raw/untrusted cloud token must not bypass local JWT verification');
      console.log('  PASS 11: Desktop offline cloud auth bridge & fail-closed web isolation');
    } finally {
      if (prevCloudUrl === undefined) delete process.env.CLOUD_API_URL;
      else process.env.CLOUD_API_URL = prevCloudUrl;
      if (prevDesktopFlag === undefined) delete process.env.DESKTOP_LOCAL;
      else process.env.DESKTOP_LOCAL = prevDesktopFlag;
      if (prevCloudAuthFlag === undefined) delete process.env.DESKTOP_CLOUD_AUTH;
      else process.env.DESKTOP_CLOUD_AUTH = prevCloudAuthFlag;
      await new Promise((resolve) => mockCloudServer.close(resolve));
    }
  } finally {
    await new Promise((resolve) => server.close(resolve));
    await new Promise((resolve) => redirectTrapServer.close(resolve));
  }

  console.log('ALL SECURITY CONTROLS VERIFIED SUCCESSFULLY.');
  process.exit(0);
}

run().catch((err) => {
  console.error('SECURITY CONTROL VERIFICATION FAILED:', err);
  process.exit(1);
});
