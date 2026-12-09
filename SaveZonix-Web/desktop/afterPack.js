const fs = require('fs');
const path = require('path');

function shouldCopyRel(rel) {
  if (!rel) return true;
  if (rel === '@types' || rel.startsWith('@types/') || rel.includes('/@types/')) return false;
  if (rel === '.cache' || rel.startsWith('.cache/') || rel.includes('/.cache/')) return false;
  if (rel === 'node_modules' || rel.startsWith('node_modules/')) return false;
  if (rel.endsWith('.map') || rel.endsWith('.tsbuildinfo')) return false;
  return true;
}

function findInstalledPackage(pkgName, startDirs) {
  for (const base of startDirs) {
    let curr = path.resolve(base);
    while (true) {
      const candidate = path.join(curr, 'node_modules', pkgName);
      if (fs.existsSync(path.join(candidate, 'package.json'))) {
        return candidate;
      }
      const parent = path.dirname(curr);
      if (parent === curr) break;
      curr = parent;
    }
  }
  return null;
}

function copySinglePackage(srcPkgDir, destPkgDir) {
  fs.mkdirSync(path.dirname(destPkgDir), { recursive: true });
  fs.cpSync(srcPkgDir, destPkgDir, {
    recursive: true,
    force: true,
    dereference: true,
    filter: (src) => {
      const rel = path.relative(srcPkgDir, src).replace(/\\/g, '/');
      return shouldCopyRel(rel);
    }
  });
}

function copyServerDependencyClosure(serverDir, rootDir, destNodeModules) {
  const serverPkg = JSON.parse(fs.readFileSync(path.join(serverDir, 'package.json'), 'utf8'));
  const visitedSrc = new Set();
  const topLevelPlaced = new Map(); // pkgName -> version
  const queue = [];

  for (const dep of Object.keys(serverPkg.dependencies || {})) {
    queue.push({ pkgName: dep, searchDirs: [serverDir, rootDir], destNodeModulesDir: destNodeModules });
  }

  while (queue.length > 0) {
    const { pkgName, searchDirs, destNodeModulesDir } = queue.shift();
    const srcPkgDir = findInstalledPackage(pkgName, searchDirs);
    if (!srcPkgDir) continue;

    let pkgJson = {};
    try {
      pkgJson = JSON.parse(fs.readFileSync(path.join(srcPkgDir, 'package.json'), 'utf8'));
    } catch {
      continue;
    }
    const ver = pkgJson.version || '0.0.0';

    let targetDestDir = path.join(destNodeModules, pkgName);
    if (topLevelPlaced.has(pkgName)) {
      if (topLevelPlaced.get(pkgName) === ver) {
        // Already placed top-level at this exact version
      } else {
        targetDestDir = path.join(destNodeModulesDir, pkgName);
      }
    } else {
      topLevelPlaced.set(pkgName, ver);
    }

    const visitKey = `${srcPkgDir}->${targetDestDir}`;
    if (visitedSrc.has(visitKey)) continue;
    visitedSrc.add(visitKey);

    copySinglePackage(srcPkgDir, targetDestDir);

    const childDeps = Object.keys({
      ...(pkgJson.dependencies || {}),
      ...(pkgJson.optionalDependencies || {})
    });
    for (const child of childDeps) {
      queue.push({
        pkgName: child,
        searchDirs: [srcPkgDir, serverDir, rootDir],
        destNodeModulesDir: path.join(targetDestDir, 'node_modules')
      });
    }
  }
}

/**
 * electron-builder strips node_modules directories inside extraResources by default.
 * Resolves and copies server's full runtime dependency closure (whether local or hoisted
 * to workspace root) into resources/server/node_modules BEFORE the NSIS installer is built.
 */
exports.default = async function afterPack(context) {
  const resourcesDir = path.join(context.appOutDir, 'resources');
  const packagedServerDir = path.join(resourcesDir, 'server');
  const rootDir = path.resolve(__dirname, '..');
  const srcServerDir = path.join(rootDir, 'server');
  const destNodeModules = path.join(packagedServerDir, 'node_modules');

  // Defense-in-depth: never ship any .env inside packaged resources
  for (const envName of ['.env', '.env.local', '.env.production']) {
    const p = path.join(packagedServerDir, envName);
    if (fs.existsSync(p)) {
      fs.rmSync(p, { force: true });
    }
  }

  console.log(`  • [afterPack] Copying server runtime dependencies -> ${destNodeModules}`);
  fs.mkdirSync(destNodeModules, { recursive: true });
  copyServerDependencyClosure(srcServerDir, rootDir, destNodeModules);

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
