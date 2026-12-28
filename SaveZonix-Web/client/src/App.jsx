import React, { useState, useEffect, Suspense, lazy } from 'react';
import Navbar from './components/Navbar';
import DownloadStudio from './components/DownloadStudio';
import Hero from './components/Hero';
import Features from './components/Features';
import HowItWorks from './components/HowItWorks';
import SupportedPlatforms from './components/SupportedPlatforms';
import Pricing from './components/Pricing';
import FAQ from './components/FAQ';
import Footer from './components/Footer';
import InstallGuide from './components/InstallGuide';
import AppErrorBoundary from './components/AppErrorBoundary';
import SEOHead from './components/SEOHead';
import { setMaxFreeTrials } from './utils/trialManager';

const AuthModal = lazy(() => import('./components/AuthModal'));
const AdminDashboard = lazy(() => import('./components/AdminDashboard'));
const LegalPage = lazy(() => import('./components/LegalPage'));
const UpgradeVipModal = lazy(() => import('./components/UpgradeVipModal'));
const FeedbackPage = lazy(() => import('./components/FeedbackPage'));
const AboutPage = lazy(() => import('./components/AboutPage'));
const ContactPage = lazy(() => import('./components/ContactPage'));
const UserDashboard = lazy(() => import('./components/UserDashboard'));
const PricingPage = lazy(() => import('./components/PricingPage'));
const YouTubeDownloaderPage = lazy(() => import('./components/landing/YouTubeDownloaderPage'));
const YouTubeToMp3Page = lazy(() => import('./components/landing/YouTubeToMp3Page'));
const InstagramReelsDownloaderPage = lazy(() => import('./components/landing/InstagramReelsDownloaderPage'));
const PlaylistDownloaderPage = lazy(() => import('./components/landing/PlaylistDownloaderPage'));
const ExtensionInstallModal = lazy(() => import('./components/ExtensionInstallModal'));
const FreeTrialGatekeeperModal = lazy(() => import('./components/FreeTrialGatekeeperModal'));

export default function App() {
  const [isAuthOpen, setIsAuthOpen] = useState(() => {
    if (typeof window !== 'undefined') {
      const params = new URLSearchParams(window.location.search);
      return !!(params.get('verify_email') || params.get('reset_email'));
    }
    return false;
  });
  const [isVipOpen, setIsVipOpen] = useState(false);
  const [isExtensionModalOpen, setIsExtensionModalOpen] = useState(false);
  const [isGatekeeperOpen, setIsGatekeeperOpen] = useState(false);
  const [currentPath, setCurrentPath] = useState(window.location.pathname);
  const [user, setUser] = useState(null);
  const [appConfig, setAppConfig] = useState(null);
  const [isOnline, setIsOnline] = useState(() => (typeof navigator !== 'undefined' ? navigator.onLine : true));

  useEffect(() => {
    const onOnline = () => setIsOnline(true);
    const onOffline = () => setIsOnline(false);
    window.addEventListener('online', onOnline);
    window.addEventListener('offline', onOffline);
    return () => {
      window.removeEventListener('online', onOnline);
      window.removeEventListener('offline', onOffline);
    };
  }, []);

  useEffect(() => {
    // Check local storage for logged-in user and verify session token with backend
    const storedUser = localStorage.getItem('savezonix_user');
    const token = localStorage.getItem('savezonix_token');
    if (storedUser) {
      try {
        setUser(JSON.parse(storedUser));
      } catch {
        localStorage.removeItem('savezonix_user');
      }
    }

    if (storedUser || token) {
      fetch('/api/auth/me', {
        headers: token ? { Authorization: `Bearer ${token}` } : undefined,
        credentials: 'include'
      })
        .then(async (res) => {
          if (res.status === 401 || res.status === 403 || res.status === 404) {
            localStorage.removeItem('savezonix_token');
            localStorage.removeItem('savezonix_user');
            setUser(null);
            return;
          }
          if (res.ok) {
            const me = await res.json().catch(() => null);
            if (me && me.id) {
              localStorage.setItem('savezonix_user', JSON.stringify(me));
              setUser(me);
            }
          }
        })
        .catch(() => {});
    }

    // Ping Render backend in background to wake up cold container immediately
    try {
      fetch('/api/health').catch(() => {});
    } catch {}

    // Fetch dynamic app config
    fetch('/api/app-config')
      .then((res) => res.json())
      .then((data) => {
        setAppConfig(data);
        const limit = data.guestDailyLimit || data.freeDailyLimit || 3;
        setMaxFreeTrials(limit);
      })
      .catch(() => {
        setAppConfig({
          privateMode: true,
          latestAppVersion: '2.5.4',
          freeDailyLimit: 3,
          guestDailyLimit: 3,
          guestMaxQuality: '720p',
          freeMaxQuality: '720p',
          vipMonthlyPriceINR: 99,
          vipAnnualPriceINR: 799,
          vipLifetimePriceINR: 1999
        });
        setMaxFreeTrials(3);
      });
  }, []);

  const privateMode = appConfig ? Boolean(appConfig.privateMode) : true;

  useEffect(() => {
    if (typeof window !== 'undefined') {
      window.__SAVEZONIX_PRIVATE_MODE__ = privateMode;
    }
    if (typeof document !== 'undefined') {
      let el = document.querySelector('meta[name="robots"]');
      if (!el) {
        el = document.createElement('meta');
        el.setAttribute('name', 'robots');
        document.head.appendChild(el);
      }
      el.setAttribute(
        'content',
        privateMode
          ? 'noindex, nofollow'
          : 'index, follow, max-image-preview:large, max-snippet:-1, max-video-preview:-1'
      );
    }
  }, [privateMode]);

  // Listen for browser back / forward buttons
  useEffect(() => {
    const handlePopState = () => {
      setCurrentPath(window.location.pathname);
    };
    window.addEventListener('popstate', handlePopState);
    return () => window.removeEventListener('popstate', handlePopState);
  }, []);

  function scrollToHashSection(hash) {
    if (!hash) return;
    let attempts = 0;
    const tryScroll = () => {
      const target = document.querySelector(hash);
      if (target) {
        target.scrollIntoView({ behavior: 'smooth', block: 'start' });
        return;
      }
      if (attempts < 12) {
        attempts += 1;
        requestAnimationFrame(tryScroll);
      }
    };
    requestAnimationFrame(tryScroll);
  }

  // Handle cross-page hash scrolling on initial page load and browser navigation
  useEffect(() => {
    const hash = window.location.hash;
    if (hash && (currentPath === '/' || currentPath === '')) {
      scrollToHashSection(hash);
    }
  }, [currentPath]);

  function navigate(path) {
    const raw = path || '/';
    const hashIdx = raw.indexOf('#');
    const pathPart = (hashIdx >= 0 ? raw.slice(0, hashIdx) : raw) || '/';
    const hashPart = hashIdx >= 0 ? raw.slice(hashIdx) : '';

    window.history.pushState({}, '', raw);
    setCurrentPath(pathPart);

    if (hashPart) {
      scrollToHashSection(hashPart);
    } else {
      window.scrollTo(0, 0);
    }
  }

  function handleLogout() {
    const token = localStorage.getItem('savezonix_token');
    fetch('/api/auth/logout', {
      method: 'POST',
      headers: token ? { Authorization: `Bearer ${token}` } : undefined,
      credentials: 'include'
    }).catch(() => {});
    localStorage.removeItem('savezonix_token');
    localStorage.removeItem('savezonix_user');
    localStorage.removeItem('savezonix_cloud_token');
    localStorage.removeItem('savezonix_cloud_user');
    localStorage.removeItem('savezonix_admin_token');
    localStorage.removeItem('savezonix_admin_user');
    localStorage.removeItem('savezonix_admin_key');
    try {
      ['sz_cache_stats', 'sz_cache_users', 'sz_cache_downloads', 'sz_cache_diagnostics', 'sz_cache_dbStatus', 'sz_cache_settings', 'sz_cache_feedbacks'].forEach((k) => sessionStorage.removeItem(k));
    } catch {}
    setUser(null);
  }

  const normalizedPath = (currentPath || '/').replace(/\/+$/, '') || '/';
  const isHomeRoute = normalizedPath === '/' || normalizedPath === '/playlist';
  const isAdminRoute = normalizedPath === '/admin' || normalizedPath.startsWith('/admin/');
  const isLegalRoute = ['/privacy', '/terms', '/dmca', '/disclaimer', '/refund'].includes(normalizedPath);
  const isFeedbackRoute = normalizedPath === '/feedback' || normalizedPath === '/uninstall';
  const isAboutRoute = normalizedPath === '/about';
  const isContactRoute = normalizedPath === '/contact';
  const isDashboardRoute = normalizedPath === '/dashboard';
  const isPricingRoute = normalizedPath === '/pricing';
  const isYouTubeDownloader = normalizedPath === '/youtube-downloader';
  const isYouTubeToMp3 = normalizedPath === '/youtube-to-mp3';
  const isInstagramReels = normalizedPath === '/instagram-reels-downloader';
  const isPlaylistDownloader = normalizedPath === '/playlist-downloader';
  const isKnownRoute = isHomeRoute || isAdminRoute || isLegalRoute || isFeedbackRoute || isAboutRoute || isContactRoute || isDashboardRoute || isPricingRoute || isYouTubeDownloader || isYouTubeToMp3 || isInstagramReels || isPlaylistDownloader;
  const legalType = isLegalRoute ? normalizedPath.replace('/', '') : 'privacy';
  const isPrivateLocked = Boolean(privateMode && !user && isKnownRoute && !isAdminRoute && !isLegalRoute && !isContactRoute);

  return (
    <AppErrorBoundary>
    <div className="app-wrapper">
      {!isOnline && (
        <div
          role="status"
          style={{
            background: '#7f1d1d',
            color: '#fecaca',
            textAlign: 'center',
            padding: '8px 14px',
            fontSize: '12.5px',
            fontWeight: 700
          }}
        >
          You are offline — reconnect to analyze or download new videos.
        </div>
      )}
      <Navbar
        appConfig={appConfig}
        privateMode={privateMode}
        user={user}
        onOpenAuth={() => setIsAuthOpen(true)}
        onOpenVip={() => setIsVipOpen(true)}
        onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
        onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
        onLogout={handleLogout}
        onOpenAdmin={() => navigate('/admin/overview')}
        onNavigate={navigate}
        currentPath={normalizedPath}
      />

      <main>
        <Suspense fallback={<div style={{ padding: '48px 16px', textAlign: 'center', color: '#94a3b8', fontSize: '13.5px' }}>Loading SaveZonix...</div>}>
        {!isKnownRoute ? (
          <section style={{ maxWidth: '580px', margin: '80px auto', padding: '0 16px' }}>
            <SEOHead
              title="404 Page Not Found — SaveZonix"
              description="The requested page could not be found."
              privateMode={true}
            />
            <div style={{
              background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.9) 0%, rgba(10, 15, 29, 0.98) 100%)',
              border: '1px solid rgba(148, 163, 184, 0.25)',
              borderRadius: '20px',
              padding: '40px 28px',
              textAlign: 'center',
              boxShadow: '0 24px 60px rgba(0, 0, 0, 0.5)'
            }}>
              <div style={{ fontSize: '13px', fontWeight: '800', color: '#38bdf8', letterSpacing: '1px', marginBottom: '10px' }}>404 • NOT FOUND</div>
              <h1 style={{ fontSize: 'clamp(1.6rem, 3vw, 2rem)', fontWeight: '800', color: '#f8fafc', margin: '0 0 12px 0' }}>
                Page Not Found
              </h1>
              <p style={{ color: '#94a3b8', fontSize: '0.95rem', lineHeight: '1.6', margin: '0 0 24px 0' }}>
                The page you requested does not exist or has moved.
              </p>
              <button
                type="button"
                onClick={() => navigate('/')}
                style={{
                  background: 'linear-gradient(135deg, #0284c7 0%, #2563eb 100%)',
                  color: '#fff',
                  border: 'none',
                  padding: '12px 26px',
                  borderRadius: '10px',
                  fontSize: '15px',
                  fontWeight: '700',
                  cursor: 'pointer'
                }}
              >
                Back to Home
              </button>
            </div>
          </section>
        ) : isPrivateLocked ? (
          <section style={{ maxWidth: '640px', margin: '80px auto', padding: '0 16px' }}>
            <SEOHead
              title="SaveZonix — Private Access Required"
              description="Private project. Authorized access only."
              privateMode={true}
            />
            <div style={{
              background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.9) 0%, rgba(10, 15, 29, 0.98) 100%)',
              border: '1px solid rgba(56, 189, 248, 0.3)',
              borderRadius: '20px',
              padding: '40px 28px',
              textAlign: 'center',
              boxShadow: '0 24px 60px rgba(0, 0, 0, 0.5)'
            }}>
              <div style={{
                display: 'inline-block',
                padding: '5px 14px',
                borderRadius: '999px',
                background: 'rgba(245, 158, 11, 0.14)',
                border: '1px solid rgba(245, 158, 11, 0.35)',
                color: '#fbbf24',
                fontSize: '12px',
                fontWeight: '800',
                letterSpacing: '0.6px',
                marginBottom: '16px'
              }}>
                PRIVATE MODE ACTIVE
              </div>
              <h1 style={{ fontSize: 'clamp(1.6rem, 3vw, 2.1rem)', fontWeight: '800', color: '#f8fafc', margin: '0 0 12px 0' }}>
                Private Project — Sign In Required
              </h1>
              <p style={{ color: '#94a3b8', fontSize: '0.96rem', lineHeight: '1.6', margin: '0 0 24px 0' }}>
                This is a private project. Guest downloads and public feature pages are currently disabled. Please sign in with an authorized account to continue.
              </p>
              <button
                type="button"
                onClick={() => setIsAuthOpen(true)}
                style={{
                  background: 'linear-gradient(135deg, #0284c7 0%, #2563eb 100%)',
                  color: '#fff',
                  border: 'none',
                  padding: '12px 28px',
                  borderRadius: '10px',
                  fontSize: '15px',
                  fontWeight: '700',
                  cursor: 'pointer'
                }}
              >
                Sign In / Authorized Access
              </button>
            </div>
          </section>
        ) : isAdminRoute ? (
          <AdminDashboard
            user={user}
            currentPath={currentPath}
            onNavigate={navigate}
            onBack={() => navigate('/')}
            onOpenAuth={() => setIsAuthOpen(true)}
            onLogout={handleLogout}
          />
        ) : isLegalRoute ? (
          <LegalPage type={legalType} onNavigate={navigate} />
        ) : isFeedbackRoute ? (
          <FeedbackPage onNavigate={navigate} />
        ) : isAboutRoute ? (
          <AboutPage onNavigate={navigate} />
        ) : isContactRoute ? (
          <ContactPage onNavigate={navigate} />
        ) : isDashboardRoute ? (
          <UserDashboard
            user={user}
            privateMode={privateMode}
            onOpenAuth={() => setIsAuthOpen(true)}
            onOpenVip={() => setIsVipOpen(true)}
            onNavigate={navigate}
          />
        ) : isPricingRoute ? (
          privateMode ? (
            <section style={{ maxWidth: '640px', margin: '80px auto', padding: '0 16px' }}>
              <SEOHead title="Pricing Unavailable — SaveZonix" privateMode={true} />
              <div style={{ background: 'rgba(15, 23, 42, 0.85)', border: '1px solid rgba(255,255,255,0.1)', borderRadius: '18px', padding: '32px', textAlign: 'center' }}>
                <h1 style={{ fontSize: '1.5rem', color: '#f8fafc', marginBottom: '10px' }}>Pricing &amp; Payments Disabled</h1>
                <p style={{ color: '#94a3b8', marginBottom: '20px' }}>Paid plans and checkouts are disabled while the project is in Private Mode.</p>
                <button type="button" onClick={() => navigate('/')} style={{ background: '#0284c7', color: '#fff', border: 'none', padding: '10px 20px', borderRadius: '8px', fontWeight: 700, cursor: 'pointer' }}>
                  Back to Home
                </button>
              </div>
            </section>
          ) : (
            <PricingPage
              user={user}
              appConfig={appConfig}
              onOpenAuth={() => setIsAuthOpen(true)}
              onNavigate={navigate}
            />
          )
        ) : isYouTubeDownloader ? (
          <YouTubeDownloaderPage
            user={user}
            appConfig={appConfig}
            onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
            onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            onOpenVip={() => setIsVipOpen(true)}
            onNavigate={navigate}
          />
        ) : isYouTubeToMp3 ? (
          <YouTubeToMp3Page
            user={user}
            appConfig={appConfig}
            onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
            onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            onOpenVip={() => setIsVipOpen(true)}
            onNavigate={navigate}
          />
        ) : isInstagramReels ? (
          <InstagramReelsDownloaderPage
            user={user}
            appConfig={appConfig}
            onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
            onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            onOpenVip={() => setIsVipOpen(true)}
            onNavigate={navigate}
          />
        ) : isPlaylistDownloader ? (
          <PlaylistDownloaderPage
            user={user}
            appConfig={appConfig}
            onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
            onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            onOpenVip={() => setIsVipOpen(true)}
            onNavigate={navigate}
          />
        ) : (
          <>
            <SEOHead />
            <Hero
              appConfig={appConfig}
              onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            />
            <div id="studio" style={{ scrollMarginTop: '104px' }}>
              <DownloadStudio
                user={user}
                appConfig={appConfig}
                privateMode={privateMode}
                initialTab={normalizedPath === '/playlist' ? 'playlist' : 'single'}
                onOpenGatekeeper={() => setIsGatekeeperOpen(true)}
                onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
                onOpenVip={() => setIsVipOpen(true)}
              />
            </div>
            <SupportedPlatforms />
            <Features />
            <HowItWorks />
            <InstallGuide
              appConfig={appConfig}
              onOpenExtensionModal={() => setIsExtensionModalOpen(true)}
            />
            {!privateMode && (
              <Pricing
                appConfig={appConfig}
                onSelectVip={() => setIsVipOpen(true)}
              />
            )}
            <FAQ appConfig={appConfig} />
          </>
        )}
        </Suspense>
      </main>

      {!isAdminRoute && (
        <Footer
          privateMode={privateMode}
          user={user}
          onOpenAdmin={() => navigate('/admin/overview')}
          onOpenLegal={(type) => navigate(`/${type}`)}
          onNavigate={navigate}
        />
      )}

      <Suspense fallback={null}>
        <AuthModal
          isOpen={isAuthOpen}
          onClose={() => setIsAuthOpen(false)}
          onAuthSuccess={(u) => setUser(u)}
        />

        {!privateMode && (
          <UpgradeVipModal
            isOpen={isVipOpen}
            onClose={() => setIsVipOpen(false)}
            user={user}
            appConfig={appConfig}
            onOpenAuth={() => setIsAuthOpen(true)}
            onSuccess={(u) => setUser(u)}
          />
        )}

        <ExtensionInstallModal
          isOpen={isExtensionModalOpen}
          onClose={() => setIsExtensionModalOpen(false)}
        />

        <FreeTrialGatekeeperModal
          isOpen={isGatekeeperOpen}
          appConfig={appConfig}
          privateMode={privateMode}
          onClose={() => setIsGatekeeperOpen(false)}
          onOpenExtension={() => setIsExtensionModalOpen(true)}
          onOpenVip={() => setIsVipOpen(true)}
          onOpenAuth={() => setIsAuthOpen(true)}
        />
      </Suspense>
    </div>
    </AppErrorBoundary>
  );
}
