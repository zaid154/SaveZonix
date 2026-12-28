import React, { useState, useEffect } from 'react';
import { Smartphone, Monitor, Puzzle, Download, Share2, Check, Copy, RefreshCw, ShieldCheck } from 'lucide-react';

const BUNDLED_WIN_PATH = '%LocalAppData%\\Programs\\SaveZonix\\Extension';

export default function InstallGuide({ appConfig, onOpenExtensionModal }) {
  const [activePlatform, setActivePlatform] = useState(() => {
    if (typeof navigator !== 'undefined' && /Android|iPhone|iPad|iPod/i.test(navigator.userAgent)) {
      return 'mobile-app';
    }
    return 'desktop-app';
  });
  const [deferredPrompt, setDeferredPrompt] = useState(null);
  const [isInstalled, setIsInstalled] = useState(false);
  const [copiedPath, setCopiedPath] = useState(false);
  const [installMessage, setInstallMessage] = useState('');

  const latestVersion = appConfig?.latestAppVersion || '2.5.4';
  const extVersion = appConfig?.extensionVersion || latestVersion;
  const desktopDownloadUrl =
    appConfig?.appDownloadUrl ||
    `https://github.com/zaid154/SaveZonix/releases/latest`;
  const extensionZipUrl = appConfig?.extensionDownloadUrl || '/SaveZonix-Extension.zip';

  useEffect(() => {
    if (typeof window === 'undefined') return;
    if (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches) {
      setIsInstalled(true);
    }

    const onBeforeInstall = (e) => {
      e.preventDefault();
      setDeferredPrompt(e);
    };
    const onAppInstalled = () => {
      setIsInstalled(true);
      setDeferredPrompt(null);
      setInstallMessage('SaveZonix Mobile App installed! Share any video link directly to SaveZonix.');
    };

    window.addEventListener('beforeinstallprompt', onBeforeInstall);
    window.addEventListener('appinstalled', onAppInstalled);
    return () => {
      window.removeEventListener('beforeinstallprompt', onBeforeInstall);
      window.removeEventListener('appinstalled', onAppInstalled);
    };
  }, []);

  const handlePwaInstall = async () => {
    if (!deferredPrompt) {
      setInstallMessage('Open browser menu (⋮ on Android Chrome or Share on iOS Safari) and tap "Install app" / "Add to Home Screen".');
      return;
    }
    try {
      deferredPrompt.prompt();
      const choice = await deferredPrompt.userChoice;
      if (choice?.outcome === 'accepted') {
        setInstallMessage('Installing SaveZonix Mobile App...');
      }
      setDeferredPrompt(null);
    } catch {
      setInstallMessage('Use browser menu → Install app / Add to Home Screen.');
    }
  };

  const handleCopyPath = () => {
    if (!navigator.clipboard) return;
    navigator.clipboard.writeText(BUNDLED_WIN_PATH).then(() => {
      setCopiedPath(true);
      setTimeout(() => setCopiedPath(false), 2200);
    }).catch(() => {});
  };

  const tabs = [
    { id: 'mobile-app', label: 'Mobile App (PWA)', icon: Smartphone },
    { id: 'mobile-ext', label: 'Mobile Extension', icon: Puzzle },
    { id: 'desktop-app', label: 'Desktop App (Win)', icon: Monitor },
    { id: 'desktop-ext', label: 'Desktop Extension', icon: Puzzle }
  ];

  return (
    <section className="section-container" id="install-guide" style={{ scrollMarginTop: '90px' }}>
      <div className="section-header">
        <span className="section-tag">Install &amp; Auto-Update</span>
        <h2 className="section-title">Use SaveZonix on Mobile &amp; Desktop</h2>
        <p className="section-desc">
          Step-by-step setup for Android, iOS, Windows Desktop, and Browser Extensions — with automatic updates whenever a new version is released.
        </p>
      </div>

      {/* Platform Switcher Tabs */}
      <div
        role="tablist"
        aria-label="Installation Platforms"
        style={{
          display: 'flex',
          flexWrap: 'wrap',
          justifyContent: 'center',
          gap: '10px',
          marginBottom: '24px'
        }}
      >
        {tabs.map((tab) => {
          const Icon = tab.icon;
          const isActive = activePlatform === tab.id;
          return (
            <button
              key={tab.id}
              type="button"
              role="tab"
              aria-selected={isActive}
              onClick={() => setActivePlatform(tab.id)}
              style={{
                display: 'inline-flex',
                alignItems: 'center',
                gap: '8px',
                padding: '10px 16px',
                borderRadius: '12px',
                border: isActive ? '1px solid rgba(56, 189, 248, 0.6)' : '1px solid #1e293b',
                background: isActive ? 'rgba(56, 189, 248, 0.14)' : '#0a0f1d',
                color: isActive ? '#38bdf8' : '#cbd5e1',
                fontSize: '13.5px',
                fontWeight: 700,
                cursor: 'pointer',
                transition: 'all 0.18s ease'
              }}
            >
              <Icon size={16} />
              <span>{tab.label}</span>
            </button>
          );
        })}
      </div>

      {/* Card Body */}
      <div
        style={{
          maxWidth: '820px',
          margin: '0 auto',
          background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.86) 0%, rgba(10, 15, 29, 0.96) 100%)',
          border: '1px solid rgba(56, 189, 248, 0.2)',
          borderRadius: '18px',
          padding: '26px',
          boxShadow: '0 20px 50px rgba(0, 0, 0, 0.45)'
        }}
      >
        {activePlatform === 'mobile-app' && (
          <div>
            <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: '12px', marginBottom: '16px' }}>
              <div>
                <h3 style={{ fontSize: '19px', fontWeight: 800, color: '#f8fafc', margin: '0 0 4px 0' }}>
                  Install SaveZonix Mobile App (Android &amp; iOS)
                </h3>
                <p style={{ fontSize: '13px', color: '#94a3b8', margin: 0 }}>
                  Works like a native app with <strong>Share → SaveZonix</strong> from YouTube &amp; Instagram, and auto-updates silently.
                </p>
              </div>
              <button
                type="button"
                onClick={handlePwaInstall}
                disabled={isInstalled}
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '8px',
                  padding: '11px 18px',
                  borderRadius: '10px',
                  border: 'none',
                  background: isInstalled ? '#065f46' : 'linear-gradient(135deg, #38bdf8 0%, #0284c7 100%)',
                  color: isInstalled ? '#ecfdf5' : '#030816',
                  fontSize: '13.5px',
                  fontWeight: 800,
                  cursor: isInstalled ? 'default' : 'pointer'
                }}
              >
                <Download size={16} />
                <span>{isInstalled ? 'Installed on Device' : 'Install Mobile App'}</span>
              </button>
            </div>

            {installMessage && (
              <div style={{ padding: '10px 14px', borderRadius: '10px', background: 'rgba(56, 189, 248, 0.12)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#bae6fd', fontSize: '13px', marginBottom: '14px' }}>
                {installMessage}
              </div>
            )}

            <ol style={{ margin: 0, paddingLeft: '20px', color: '#cbd5e1', fontSize: '13.5px', lineHeight: 1.75 }}>
              <li><strong>Android (Chrome / Edge):</strong> Tap <strong>Install Mobile App</strong> above (or tap browser <strong>⋮ Menu → Install app</strong>).</li>
              <li><strong>iPhone / iPad (Safari):</strong> Tap the <strong>Share</strong> icon and select <strong>Add to Home Screen</strong>.</li>
              <li><strong>1-Tap Video Download:</strong> In YouTube or Instagram app, tap <strong>Share → SaveZonix</strong> <Share2 size={13} style={{ display: 'inline', verticalAlign: 'middle' }} /> — the link opens automatically ready to download.</li>
              <li><strong>Zero Manual Updates:</strong> Every new release updates automatically in the background the next time you open the app.</li>
            </ol>
          </div>
        )}

        {activePlatform === 'mobile-ext' && (
          <div>
            <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: '12px', marginBottom: '16px' }}>
              <div>
                <h3 style={{ fontSize: '19px', fontWeight: 800, color: '#f8fafc', margin: '0 0 4px 0' }}>
                  Add SaveZonix Extension on Mobile (Android)
                </h3>
                <p style={{ fontSize: '13px', color: '#94a3b8', margin: 0 }}>
                  Standard Chrome on Android blocks extensions. Use <strong>Kiwi Browser</strong> or <strong>Mises Browser</strong> to run the full SaveZonix extension (v{extVersion}).
                </p>
              </div>
              <a
                href={extensionZipUrl}
                download="SaveZonix-Extension.zip"
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '8px',
                  padding: '11px 18px',
                  borderRadius: '10px',
                  background: 'linear-gradient(135deg, #38bdf8 0%, #0284c7 100%)',
                  color: '#030816',
                  fontSize: '13.5px',
                  fontWeight: 800,
                  textDecoration: 'none'
                }}
              >
                <Download size={16} />
                <span>Download Extension ZIP</span>
              </a>
            </div>

            <ol style={{ margin: 0, paddingLeft: '20px', color: '#cbd5e1', fontSize: '13.5px', lineHeight: 1.75 }}>
              <li>Install <strong>Kiwi Browser</strong> or <strong>Mises Browser</strong> from Google Play Store.</li>
              <li>Tap <strong>Download Extension ZIP</strong> above to save <code>SaveZonix-Extension.zip</code> to your phone.</li>
              <li>Open <code>chrome://extensions</code> in Kiwi/Mises Browser and turn ON <strong>Developer mode</strong>.</li>
              <li>Tap <strong>+ (from .zip/.crx/.user.js)</strong> and select the downloaded <code>SaveZonix-Extension.zip</code>.</li>
            </ol>
          </div>
        )}

        {activePlatform === 'desktop-app' && (
          <div>
            <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: '12px', marginBottom: '16px' }}>
              <div>
                <h3 style={{ fontSize: '19px', fontWeight: 800, color: '#f8fafc', margin: '0 0 4px 0' }}>
                  Install SaveZonix Desktop App (Windows v{latestVersion})
                </h3>
                <p style={{ fontSize: '13px', color: '#94a3b8', margin: 0 }}>
                  Multi-threaded 4K/8K muxing engine with automatic silent updates whenever new code is pushed.
                </p>
              </div>
              <a
                href={desktopDownloadUrl}
                target="_blank"
                rel="noopener noreferrer"
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '8px',
                  padding: '11px 18px',
                  borderRadius: '10px',
                  background: 'linear-gradient(135deg, #38bdf8 0%, #0284c7 100%)',
                  color: '#030816',
                  fontSize: '13.5px',
                  fontWeight: 800,
                  textDecoration: 'none'
                }}
              >
                <Download size={16} />
                <span>Download Windows Setup</span>
              </a>
            </div>

            <ol style={{ margin: 0, paddingLeft: '20px', color: '#cbd5e1', fontSize: '13.5px', lineHeight: 1.75 }}>
              <li>Download and run <code>SaveZonix-Setup-v{latestVersion}.exe</code> (no admin rights required).</li>
              <li>The installer automatically registers the Chrome Native Launcher and bundles the latest Extension inside <code>%LocalAppData%\Programs\SaveZonix\Extension</code>.</li>
              <li><strong>Silent Auto-Update <RefreshCw size={13} style={{ display: 'inline', verticalAlign: 'middle' }} />:</strong> Whenever a new release is published on GitHub, the running desktop app verifies SHA-256 and silently installs the update automatically.</li>
            </ol>
          </div>
        )}

        {activePlatform === 'desktop-ext' && (
          <div>
            <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: '12px', marginBottom: '16px' }}>
              <div>
                <h3 style={{ fontSize: '19px', fontWeight: 800, color: '#f8fafc', margin: '0 0 4px 0' }}>
                  Add SaveZonix Extension on Desktop (Chrome / Edge / Brave)
                </h3>
                <p style={{ fontSize: '13px', color: '#94a3b8', margin: 0 }}>
                  Load from the Desktop App&apos;s bundled folder so it auto-syncs &amp; reloads automatically on every app update.
                </p>
              </div>
              <button
                type="button"
                onClick={onOpenExtensionModal}
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '8px',
                  padding: '11px 18px',
                  borderRadius: '10px',
                  border: 'none',
                  background: 'linear-gradient(135deg, #38bdf8 0%, #0284c7 100%)',
                  color: '#030816',
                  fontSize: '13.5px',
                  fontWeight: 800,
                  cursor: 'pointer'
                }}
              >
                <Puzzle size={16} />
                <span>Open Full Extension Wizard</span>
              </button>
            </div>

            <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap', padding: '10px 12px', borderRadius: '10px', background: '#050811', border: '1px solid #1e293b', marginBottom: '14px' }}>
              <code style={{ color: '#38bdf8', fontSize: '12.5px', flex: 1, overflowWrap: 'anywhere' }}>{BUNDLED_WIN_PATH}</code>
              <button
                type="button"
                onClick={handleCopyPath}
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '6px',
                  padding: '6px 10px',
                  borderRadius: '8px',
                  border: '1px solid #334155',
                  background: '#0f172a',
                  color: copiedPath ? '#34d399' : '#e2e8f0',
                  fontSize: '12px',
                  fontWeight: 700,
                  cursor: 'pointer'
                }}
              >
                {copiedPath ? <Check size={14} /> : <Copy size={14} />}
                <span>{copiedPath ? 'Copied' : 'Copy Path'}</span>
              </button>
            </div>

            <ol style={{ margin: 0, paddingLeft: '20px', color: '#cbd5e1', fontSize: '13.5px', lineHeight: 1.75 }}>
              <li>Open <code>chrome://extensions</code> and enable <strong>Developer mode</strong> (top-right).</li>
              <li>Click <strong>Load unpacked</strong> and paste the bundled path above (or extract <code>SaveZonix-Extension.zip</code>).</li>
              <li>Pin <strong>SaveZonix</strong> from the Extensions puzzle icon <ShieldCheck size={13} style={{ display: 'inline', verticalAlign: 'middle' }} /> — when loaded from the bundled folder, it auto-reloads whenever the desktop app updates.</li>
            </ol>
          </div>
        )}
      </div>
    </section>
  );
}
