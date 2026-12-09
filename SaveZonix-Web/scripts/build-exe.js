/**
 * SaveZonix Desktop Installer Builder (Pure Node.js + Electron / electron-builder)
 * Rebuilds latest React/Vite client, patches ytdl-core, installs Electron deps if missing,
 * and outputs downloads/SaveZonix-Setup.exe (NSIS x64).
 */
const fs = require('fs');
const path = require('path');
const { execSync } = require('child_process');

const rootDir = path.resolve(__dirname, '..');
const clientDir = path.join(rootDir, 'client');
const serverDir = path.join(rootDir, 'server');
const desktopDir = path.join(rootDir, 'desktop');
const downloadsDir = path.join(rootDir, 'downloads');

function run(cmd, cwd = rootDir) {
  console.log(`\n> [${path.relative(rootDir, cwd) || 'root'}] ${cmd}`);
  execSync(cmd, { cwd, stdio: 'inherit' });
}

function main() {
  console.log('==========================================================');
  console.log('  SaveZonix MERN Desktop EXE Builder (Electron + NSIS)');
  console.log('==========================================================');

  const iconPath = path.join(desktopDir, 'assets', 'app.ico');
  if (!fs.existsSync(iconPath)) {
    throw new Error(`Desktop icon missing at ${iconPath}.`);
  }

  // 1. Build latest React + Vite SPA
  run('npm run build --prefix client', rootDir);

  // 2. Patch @distube/ytdl-core solver inside server/node_modules
  run('node patch-ytdl.js', serverDir);

  // 3. Install Electron & electron-builder inside desktop/ if needed
  const electronBin = path.join(desktopDir, 'node_modules', '.bin', process.platform === 'win32' ? 'electron-builder.cmd' : 'electron-builder');
  if (!fs.existsSync(electronBin)) {
    console.log('\nInstalling Electron and electron-builder in desktop/ ...');
    run('npm install', desktopDir);
  }

  // 4. Build Windows NSIS Setup EXE via electron-builder
  if (!fs.existsSync(downloadsDir)) {
    fs.mkdirSync(downloadsDir, { recursive: true });
  }
  run('npm run pack', desktopDir);

  // 5. Verify unpacked payload safety & completeness before cleaning up intermediate artifacts
  const unpackedRes = path.join(downloadsDir, 'win-unpacked', 'resources');
  if (fs.existsSync(path.join(unpackedRes, 'server', '.env'))) {
    throw new Error('SECURITY ABORT: server/.env must never be bundled into the installer!');
  }
  const requiredInBundle = [
    path.join(unpackedRes, 'client', 'dist', 'index.html'),
    path.join(unpackedRes, 'Extension', 'manifest.json'),
    path.join(unpackedRes, 'server', 'server.js'),
    path.join(unpackedRes, 'server', '.env.example'),
    path.join(unpackedRes, 'server', 'node_modules', 'ffmpeg-static', 'ffmpeg.exe')
  ];
  for (const reqFile of requiredInBundle) {
    if (!fs.existsSync(reqFile)) {
      throw new Error(`Missing required file in packaged Electron bundle: ${reqFile}`);
    }
  }

  // 6. Clean electron-builder intermediate folders/blockmaps in downloads/
  for (const name of fs.readdirSync(downloadsDir)) {
    if (
      name === 'win-unpacked' ||
      name === 'builder-debug.yml' ||
      name === 'builder-effective-config.yaml' ||
      name === 'latest.yml' ||
      name.endsWith('.blockmap') ||
      name.endsWith('.nsis.7z')
    ) {
      fs.rmSync(path.join(downloadsDir, name), { recursive: true, force: true });
    }
  }

  const exePath = path.join(downloadsDir, 'SaveZonix-Setup.exe');
  if (!fs.existsSync(exePath)) {
    throw new Error(`Expected installer not found at ${exePath}`);
  }
  const sizeMB = (fs.statSync(exePath).size / (1024 * 1024)).toFixed(2);
  console.log(`\n==========================================================`);
  console.log(`  SUCCESS! Built: ${exePath} (${sizeMB} MB)`);
  console.log(`==========================================================\n`);
}

main();
