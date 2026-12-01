const { app, BrowserWindow, Menu, Tray, nativeImage, shell, dialog } = require('electron');
const path = require('path');
const fs = require('fs');
const http = require('http');
const crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');

const PORT = 5001;
const SERVER_URL = `http://localhost:${PORT}`;
const HEALTH_URL = `http://127.0.0.1:${PORT}/api/health`;

let mainWindow = null;
let tray = null;
let serverProc = null;
let ownsServer = false;
let isQuitting = false;

function getResourcesRoot() {
  return app.isPackaged ? process.resourcesPath : path.resolve(__dirname, '..');
}

function getServerDir() {
  return path.join(getResourcesRoot(), 'server');
}

function getExtensionDir() {
  const packed = path.join(getResourcesRoot(), 'Extension');
  return fs.existsSync(packed) ? packed : path.join(getResourcesRoot(), 'extension');
}

function getUserEnvPath() {
  return path.join(app.getPath('userData'), '.env');
}

function getLogFilePath() {
  const logDir = path.join(app.getPath('userData'), 'logs');
  if (!fs.existsSync(logDir)) {
    fs.mkdirSync(logDir, { recursive: true });
  }
  return path.join(logDir, 'server.log');
}

function ensureUserEnvFile() {
  const envPath = getUserEnvPath();
  if (fs.existsSync(envPath)) {
    return envPath;
  }

  const examplePath = path.join(getServerDir(), '.env.example');
  let starter = fs.existsSync(examplePath)
    ? fs.readFileSync(examplePath, 'utf8')
    : 'PORT=5001\nHOST=127.0.0.1\nNODE_ENV=production\nDESKTOP_LOCAL=true\nPRIVATE_MODE=false\nALLOW_LIVE_PAYMENTS=false\n';

  starter = starter
    .replace(
      'MONGO_URI=mongodb+srv://<username>:<password>@<cluster-host>/SaveZonixDb?retryWrites=true&w=majority',
      'MONGO_URI=mongodb://127.0.0.1:27017/SaveZonixDb'
    )
    .replace(/^PRIVATE_MODE=true$/m, 'PRIVATE_MODE=false')
    .replace('REPLACE_WITH_64_CHAR_RANDOM_JWT_SECRET', crypto.randomBytes(32).toString('hex'))
    .replace('REPLACE_WITH_SEPARATE_64_CHAR_RANDOM_OTP_AND_IP_HMAC_SECRET', crypto.randomBytes(32).toString('hex'))
    .replace('REPLACE_WITH_SEPARATE_64_CHAR_RANDOM_STREAM_SIGNING_SECRET', crypto.randomBytes(32).toString('hex'))
    .replace('REPLACE_WITH_RAZORPAY_WEBHOOK_SECRET', crypto.randomBytes(32).toString('hex'))
    .replace('REPLACE_WITH_STRONG_UNIQUE_ADMIN_PASSWORD', crypto.randomBytes(16).toString('hex'));

  fs.mkdirSync(path.dirname(envPath), { recursive: true });
  fs.writeFileSync(envPath, starter, 'utf8');
  return envPath;
}

function checkHealth(timeoutMs = 750) {
  return new Promise((resolve) => {
    const req = http.get(HEALTH_URL, (res) => {
      let body = '';
      res.on('data', (chunk) => {
        if (body.length < 4096) body += chunk;
      });
      res.on('end', () => {
        if (res.statusCode !== 200) return resolve(false);
        try {
          const parsed = JSON.parse(body);
          return resolve(Boolean(parsed && parsed.status === 'ok' && parsed.app === 'SaveZonix'));
        } catch {
          return resolve(false);
        }
      });
    });
    req.setTimeout(timeoutMs, () => {
      req.destroy();
      resolve(false);
    });
    req.on('error', () => resolve(false));
  });
}

async function waitForServerReady(maxWaitMs = 18000) {
  const startedAt = Date.now();
  while (Date.now() - startedAt < maxWaitMs) {
    if (ownsServer && serverProc && serverProc.exitCode !== null) {
      return false;
    }
    if (await checkHealth(700)) {
      return true;
    }
    await new Promise((r) => setTimeout(r, 250));
  }
  return false;
}

function appendLog(line) {
  try {
    const logPath = getLogFilePath();
    if (fs.existsSync(logPath) && fs.statSync(logPath).size > 2 * 1024 * 1024) {
      fs.writeFileSync(logPath, '');
    }
    fs.appendFileSync(logPath, `${line}\n`, 'utf8');
  } catch {
    // Ignore log write errors
  }
}

async function ensureBackendRunning() {
  if (await checkHealth(500)) {
    ownsServer = false;
    return true;
  }

  const serverDir = getServerDir();
  const serverEntry = path.join(serverDir, 'server.js');
  if (!fs.existsSync(serverEntry)) {
    dialog.showErrorBox('SaveZonix Error', `Server entry missing:\n${serverEntry}`);
    return false;
  }

  const envPath = app.isPackaged
    ? ensureUserEnvFile()
    : (fs.existsSync(path.join(serverDir, '.env')) ? path.join(serverDir, '.env') : ensureUserEnvFile());

  appendLog(`=== Starting SaveZonix Server (${new Date().toISOString()}) ===`);

  serverProc = spawn(process.execPath, [serverEntry], {
    cwd: serverDir,
    env: {
      ...process.env,
      ELECTRON_RUN_AS_NODE: '1',
      PORT: String(PORT),
      HOST: '127.0.0.1',
      DESKTOP_LOCAL: 'true',
      PRIVATE_MODE: 'false',
      SAVEZONIX_ENV_PATH: envPath
    },
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe']
  });
  ownsServer = true;

  serverProc.stdout.on('data', (chunk) => appendLog(`[OUT] ${String(chunk).trimEnd()}`));
  serverProc.stderr.on('data', (chunk) => appendLog(`[ERR] ${String(chunk).trimEnd()}`));

  const ready = await waitForServerReady(18000);
  if (!ready) {
    dialog.showErrorBox(
      'SaveZonix Startup Error',
      `Failed to start local server.\n\nLogs: ${getLogFilePath()}\nConfig: ${envPath}`
    );
    return false;
  }
  // Wake cloud auth server in background without blocking desktop startup
  fetch('https://savezonix.onrender.com/api/health', { signal: AbortSignal.timeout(4000) }).catch(() => {});
  return true;
}

function stopOwnedServer() {
  if (!ownsServer || !serverProc || serverProc.exitCode !== null) return;
  try {
    if (process.platform === 'win32' && serverProc.pid) {
      execFileSync('taskkill.exe', ['/T', '/F', '/PID', String(serverProc.pid)], { stdio: 'ignore' });
    } else {
      serverProc.kill('SIGTERM');
    }
  } catch {
    // Ignore shutdown errors
  }
  serverProc = null;
}

function getAppIcon() {
  const iconPath = path.join(__dirname, 'assets', 'app.ico');
  if (fs.existsSync(iconPath)) {
    return nativeImage.createFromPath(iconPath);
  }
  return undefined;
}

function createWindow() {
  if (mainWindow && !mainWindow.isDestroyed()) {
    if (mainWindow.isMinimized()) mainWindow.restore();
    mainWindow.show();
    mainWindow.focus();
    return;
  }

  mainWindow = new BrowserWindow({
    width: 1280,
    height: 820,
    minWidth: 960,
    minHeight: 640,
    title: 'SaveZonix',
    backgroundColor: '#0a0f1d',
    icon: path.join(__dirname, 'assets', 'app.ico'),
    autoHideMenuBar: true,
    webPreferences: {
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true
    }
  });

  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    if (url.startsWith(SERVER_URL)) {
      return { action: 'allow' };
    }
    try {
      const parsed = new URL(url);
      if (parsed.protocol === 'https:' || parsed.protocol === 'http:' || parsed.protocol === 'mailto:') {
        shell.openExternal(url);
      }
    } catch {
      // Ignore malformed URLs
    }
    return { action: 'deny' };
  });

  mainWindow.webContents.on('will-navigate', (event, navigationUrl) => {
    if (!navigationUrl.startsWith(SERVER_URL)) {
      event.preventDefault();
      try {
        const parsed = new URL(navigationUrl);
        if (parsed.protocol === 'https:' || parsed.protocol === 'http:') {
          shell.openExternal(navigationUrl);
        }
      } catch {}
    }
  });

  mainWindow.loadURL(SERVER_URL);

  mainWindow.on('close', (e) => {
    if (!isQuitting && tray) {
      e.preventDefault();
      mainWindow.hide();
    }
  });
}

function setupMenuAndTray() {
  const menuTemplate = [
    {
      label: 'SaveZonix',
      submenu: [
        { label: 'Reload Window', role: 'reload' },
        { label: 'Open in External Browser', click: () => shell.openExternal(SERVER_URL) },
        { label: 'Open Chrome Extension Folder', click: () => shell.openPath(getExtensionDir()) },
        { label: 'Configure Environment (.env)', click: () => shell.openPath(ensureUserEnvFile()) },
        { label: 'View Server Log', click: () => shell.openPath(getLogFilePath()) },
        { type: 'separator' },
        {
          label: 'Quit SaveZonix',
          click: () => {
            isQuitting = true;
            app.quit();
          }
        }
      ]
    },
    { role: 'editMenu' },
    { role: 'viewMenu' }
  ];
  Menu.setApplicationMenu(Menu.buildFromTemplate(menuTemplate));

  const icon = getAppIcon();
  if (icon && !icon.isEmpty()) {
    tray = new Tray(icon);
    tray.setToolTip('SaveZonix Desktop');
    tray.on('double-click', () => createWindow());
    tray.setContextMenu(Menu.buildFromTemplate([
      { label: 'Open SaveZonix', click: () => createWindow() },
      { label: 'Open in Browser', click: () => shell.openExternal(SERVER_URL) },
      { label: 'Open Chrome Extension Folder', click: () => shell.openPath(getExtensionDir()) },
      { label: 'Configure Environment (.env)', click: () => shell.openPath(ensureUserEnvFile()) },
      { type: 'separator' },
      {
        label: 'Quit',
        click: () => {
          isQuitting = true;
          app.quit();
        }
      }
    ]));
  }
}

const gotLock = app.requestSingleInstanceLock();
if (!gotLock) {
  app.quit();
} else {
  app.on('second-instance', () => {
    createWindow();
  });

  app.whenReady().then(async () => {
    setupMenuAndTray();
    const ok = await ensureBackendRunning();
    if (!ok) {
      isQuitting = true;
      app.quit();
      return;
    }
    createWindow();
  });

  app.on('before-quit', () => {
    isQuitting = true;
    stopOwnedServer();
  });

  app.on('window-all-closed', () => {
    if (!tray || isQuitting) {
      app.quit();
    }
  });
}
