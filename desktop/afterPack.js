const fs = require('fs');
const path = require('path');

/**
 * electron-builder strips node_modules directories inside extraResources by default.
 * This hook copies server/node_modules (filtering dev/type/map artifacts) into the
 * packaged resources/server/node_modules directory BEFORE the NSIS installer is built.
 */
exports.default = async function afterPack(context) {
  const resourcesDir = path.join(context.appOutDir, 'resources');
  const packagedServerDir = path.join(resourcesDir, 'server');
  const srcNodeModules = path.resolve(__dirname, '../server/node_modules');
  const destNodeModules = path.join(packagedServerDir, 'node_modules');

  // Defense-in-depth: never ship any .env inside packaged resources
  for (const envName of ['.env', '.env.local', '.env.production']) {
    const p = path.join(packagedServerDir, envName);
    if (fs.existsSync(p)) {
      fs.rmSync(p, { force: true });
    }
  }

  if (!fs.existsSync(srcNodeModules)) {
    throw new Error(`Missing source server/node_modules at ${srcNodeModules}`);
  }

  console.log(`  • [afterPack] Copying server/node_modules -> ${destNodeModules}`);
  fs.cpSync(srcNodeModules, destNodeModules, {
    recursive: true,
    force: true,
    filter: (src) => {
      const rel = path.relative(srcNodeModules, src).replace(/\\/g, '/');
      if (!rel) return true;
      if (rel === '@types' || rel.startsWith('@types/') || rel.includes('/@types/')) return false;
      if (rel === '.cache' || rel.startsWith('.cache/') || rel.includes('/.cache/')) return false;
      if (rel.endsWith('.map') || rel.endsWith('.tsbuildinfo')) return false;
      return true;
    }
  });

  const checkPaths = [
    path.join(destNodeModules, 'express', 'package.json'),
    path.join(destNodeModules, 'mongoose', 'package.json'),
    path.join(destNodeModules, '@distube', 'ytdl-core', 'package.json'),
    path.join(destNodeModules, 'ffmpeg-static', 'ffmpeg.exe')
  ];
  for (const p of checkPaths) {
    if (!fs.existsSync(p)) {
      throw new Error(`[afterPack] Missing expected runtime file: ${p}`);
    }
  }
  console.log('  • [afterPack] Verified server runtime dependencies & ffmpeg-static.');
};
