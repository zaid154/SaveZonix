const assert = require('assert');
const http = require('http');
const express = require('express');

process.env.RELEASE_SYNC_TOKEN = 'test_sync_secret_12345';
const configRouter = require('./routes/config');

async function run() {
  const app = express();
  app.use(express.json());
  app.use('/api/app-config', configRouter);

  const server = http.createServer(app);
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  const baseUrl = `http://127.0.0.1:${port}/api/app-config`;

  try {
    // 1. Missing token -> 401
    const res1 = await fetch(`${baseUrl}/sync-release`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ latestAppVersion: '2.5.5' })
    });
    assert.strictEqual(res1.status, 401, 'Missing token should return 401');

    // 2. Wrong token -> 401
    const res2 = await fetch(`${baseUrl}/sync-release`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'x-release-sync-token': 'wrong_token' },
      body: JSON.stringify({ latestAppVersion: '2.5.5' })
    });
    assert.strictEqual(res2.status, 401, 'Invalid token should return 401');

    // 3. Invalid semver -> 400
    const res3 = await fetch(`${baseUrl}/sync-release`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'x-release-sync-token': 'test_sync_secret_12345' },
      body: JSON.stringify({ latestAppVersion: '2.5.5-evil;rm' })
    });
    assert.strictEqual(res3.status, 400, 'Invalid semver should return 400');

    // 4. Untrusted download URL -> 400
    const res4 = await fetch(`${baseUrl}/sync-release`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'x-release-sync-token': 'test_sync_secret_12345' },
      body: JSON.stringify({
        latestAppVersion: '2.5.5',
        appDownloadUrl: 'https://evil.example.com/Setup.exe'
      })
    });
    assert.strictEqual(res4.status, 400, 'Untrusted URL should return 400');

    // 5. Public GET /api/app-config offline fallback -> 200
    const res5 = await fetch(baseUrl);
    assert.strictEqual(res5.status, 200, 'GET /api/app-config should return 200');
    const json5 = await res5.json();
    assert.strictEqual(json5.success, true);

    console.log('ALL RELEASE SYNC SECURITY TESTS PASSED (5/5)');
  } finally {
    server.close();
  }
}

run().catch((err) => {
  console.error('TEST FAILED:', err);
  process.exit(1);
});
