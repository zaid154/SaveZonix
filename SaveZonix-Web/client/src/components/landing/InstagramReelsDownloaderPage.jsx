import React from 'react';
import SEOHead from '../SEOHead';
import { AlertCircle, Puzzle, ArrowRight } from 'lucide-react';

export default function InstagramReelsDownloaderPage({ onOpenExtensionModal, onNavigate }) {
  return (
    <div className="landing-page-container" style={{ maxWidth: '920px', margin: '0 auto', padding: '40px 16px 80px' }}>
      <SEOHead
        title="Platform Compatibility Notice | SaveZonix"
        description="SaveZonix website utility supports eligible YouTube URLs only. Instagram is not supported on the website backend."
        canonical="https://savezonix-pro.vercel.app/instagram-reels-downloader"
      />

      <div style={{ background: 'rgba(15, 23, 42, 0.85)', border: '1px solid rgba(255, 255, 255, 0.1)', borderRadius: '20px', padding: '36px 28px', textAlign: 'center' }}>
        <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '6px 14px', borderRadius: '20px', background: 'rgba(245, 158, 11, 0.12)', border: '1px solid rgba(245, 158, 11, 0.35)', color: '#fbbf24', fontSize: '12px', fontWeight: '700', marginBottom: '16px' }}>
          <AlertCircle size={15} /> PLATFORM NOTICE
        </div>
        <h1 style={{ fontSize: 'clamp(1.6rem, 3vw, 2.2rem)', fontWeight: '800', color: '#fff', marginBottom: '14px' }}>
          Instagram Is Not Supported on the Web App
        </h1>
        <p style={{ color: '#94a3b8', fontSize: '0.98rem', lineHeight: '1.7', maxWidth: '640px', margin: '0 auto 24px auto' }}>
          The SaveZonix web backend only processes eligible YouTube URLs. Instagram, TikTok, Facebook, X (Twitter), Vimeo, and Dailymotion are not resolved on the website server.
        </p>

        <div style={{ background: 'rgba(56, 189, 248, 0.08)', border: '1px solid rgba(56, 189, 248, 0.25)', borderRadius: '14px', padding: '20px', maxWidth: '620px', margin: '0 auto 28px auto', textAlign: 'left' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', color: '#38bdf8', fontWeight: '700', marginBottom: '8px', fontSize: '0.95rem' }}>
            <Puzzle size={16} /> Extension: best-effort, non-DRM, permitted content
          </div>
          <p style={{ color: '#cbd5e1', fontSize: '0.88rem', lineHeight: '1.6', margin: 0 }}>
            Platform-specific browser extension adapters are disabled by default behind feature flags. Generic playback inspection is provided only locally on a best-effort basis for non-DRM content you own or have explicit permission to save.
          </p>
        </div>

        <div style={{ display: 'flex', justifyContent: 'center', gap: '12px', flexWrap: 'wrap' }}>
          <button
            onClick={() => onNavigate('/youtube-downloader')}
            style={{ background: '#0284c7', border: 'none', color: '#fff', padding: '12px 20px', borderRadius: '10px', fontSize: '0.92rem', fontWeight: '700', cursor: 'pointer', display: 'inline-flex', alignItems: 'center', gap: '8px' }}
          >
            <span>Go to YouTube Web Utility</span> <ArrowRight size={15} />
          </button>
          {onOpenExtensionModal && (
            <button
              onClick={onOpenExtensionModal}
              style={{ background: 'rgba(255, 255, 255, 0.08)', border: '1px solid rgba(255, 255, 255, 0.16)', color: '#f8fafc', padding: '12px 20px', borderRadius: '10px', fontSize: '0.92rem', fontWeight: '600', cursor: 'pointer' }}
            >
              View Extension Guide
            </button>
          )}
        </div>
      </div>
    </div>
  );
}
