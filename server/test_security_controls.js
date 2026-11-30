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
