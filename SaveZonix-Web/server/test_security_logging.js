const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const repoRoot = path.resolve(__dirname, '..');
const serverFiles = [
  path.join(repoRoot, 'server/server.js'),
  path.join(repoRoot, 'SaveZonix-Web/server/server.js')
];

for (const file of serverFiles) {
  const source = fs.readFileSync(file, 'utf8');
  const mongoConnectionLog = source.match(/console\.log\([^\n]*Connected to MongoDB[^\n]*\)/g) || [];

  assert(mongoConnectionLog.length > 0, `${path.relative(repoRoot, file)} should retain a connection status log`);
  assert(
    mongoConnectionLog.every((line) => !line.includes('MONGO_URI')),
    `${path.relative(repoRoot, file)} must not log the MongoDB connection URI`
  );
}

// Verify no server or seed module logs MONGO_URI across both server trees
function walkJs(dir) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    if (entry.name === 'node_modules' || entry.name === '.git') continue;
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...walkJs(fullPath));
    } else if (entry.name.endsWith('.js') && !entry.name.startsWith('test_')) {
      results.push(fullPath);
    }
  }
  return results;
}

const codeFiles = [
  ...walkJs(path.join(repoRoot, 'server')),
  ...walkJs(path.join(repoRoot, 'SaveZonix-Web/server'))
];

for (const file of codeFiles) {
  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
  lines.forEach((line, idx) => {
    if (/console\.(log|info|warn|error|debug)\(/.test(line) && line.includes('MONGO_URI')) {
      assert.fail(`${path.relative(repoRoot, file)}:${idx + 1} references MONGO_URI inside a console log`);
    }
  });
}

console.log(`PASS: Verified ${codeFiles.length} server files log MongoDB status without exposing MONGO_URI.`);
