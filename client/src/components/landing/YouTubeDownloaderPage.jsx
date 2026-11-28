import React from 'react';
import SEOHead from '../SEOHead';
import DownloadStudio from '../DownloadStudio';
import { Video, Sparkles, Zap, ShieldCheck, CheckCircle2, ArrowRight } from 'lucide-react';

export default function YouTubeDownloaderPage({ user, appConfig, onOpenGatekeeper, onOpenExtensionModal, onOpenVip, onNavigate }) {
  const schema = {
    "@context": "https://schema.org",
    "@type": "WebApplication",
    "name": "SaveZonix YouTube Video Utility",
    "url": "https://savezonix-pro.vercel.app/youtube-downloader",
    "description": "Save permitted YouTube videos and audio formats within your account plan limits.",
    "applicationCategory": "MultimediaApplication",
    "operatingSystem": "All",
    "offers": {
      "@type": "Offer",
      "price": "0",
      "priceCurrency": "INR"
    }
  };

  return (
    <div className="landing-page-container" style={{ maxWidth: '1200px', margin: '0 auto', padding: '30px 16px 80px' }}>
      <SEOHead
        title="YouTube Video Utility | SaveZonix"
        description="Save permitted YouTube videos and MP3 audio online according to plan quotas and quality limits."
        canonical="https://savezonix-pro.vercel.app/youtube-downloader"
        keywords="YouTube video utility, SaveZonix YouTube tool, YouTube MP4 downloader"
        schema={schema}
      />

      {/* Hero Header */}
      <header className="landing-hero-header" style={{ textAlign: 'center', marginBottom: '32px' }}>
        <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '5px 14px', borderRadius: '20px', background: 'rgba(56, 189, 248, 0.1)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#38bdf8', fontSize: '12px', fontWeight: '700', marginBottom: '14px' }}>
          <Sparkles size={14} /> YOUTUBE WEB UTILITY
        </div>
        <h1 style={{ fontSize: 'clamp(2rem, 4vw, 2.8rem)', fontWeight: '800', color: '#fff', lineHeight: '1.2', marginBottom: '16px' }}>
          YouTube Video Utility <br />
          <span style={{ background: 'linear-gradient(135deg, #38bdf8 0%, #818cf8 100%)', WebkitBackgroundClip: 'text', WebkitTextFillColor: 'transparent' }}>
            Up to 720p (Free) &amp; Up to 4K (Paid)
          </span>
        </h1>
        <p style={{ maxWidth: '720px', margin: '0 auto', color: '#94a3b8', fontSize: '1.05rem', lineHeight: '1.6' }}>
          Save YouTube videos and Shorts you own or have permission to archive according to your plan quota and resolution cap.
        </p>
      </header>

      {/* Embedded Live Downloader Studio */}
      <section style={{ marginBottom: '60px' }}>
        <DownloadStudio
          user={user}
          appConfig={appConfig}
          onOpenGatekeeper={onOpenGatekeeper}
          onOpenExtensionModal={onOpenExtensionModal}
          onOpenVip={onOpenVip}
        />
      </section>

      {/* Educational Article Content (350+ Words) */}
      <article className="landing-article-card" style={{ background: 'rgba(15, 23, 42, 0.75)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '20px', padding: '36px 30px', backdropFilter: 'blur(16px)', marginBottom: '40px' }}>
        <h2 style={{ fontSize: '1.6rem', fontWeight: '800', color: '#fff', marginBottom: '16px' }}>
          Using the SaveZonix YouTube Video Utility
        </h2>
        <p style={{ color: '#cbd5e1', lineHeight: '1.7', fontSize: '0.98rem', marginBottom: '20px' }}>
          Whether you are archiving your own YouTube channel content or Creative Commons educational material, <strong>SaveZonix</strong> lets you inspect available YouTube streams and save permitted files within your plan quota and resolution cap.
        </p>

        <h3 style={{ fontSize: '1.25rem', fontWeight: '700', color: '#38bdf8', marginTop: '28px', marginBottom: '12px' }}>
          How to Save Permitted YouTube Videos in 3 Steps
        </h3>
        <ol style={{ paddingLeft: '20px', color: '#94a3b8', lineHeight: '1.8', fontSize: '0.95rem', marginBottom: '24px' }}>
          <li><strong style={{ color: '#f1f5f9' }}>Copy Video URL:</strong> Open YouTube and copy the link of a video you own, have permission to download, or that carries a Creative Commons license.</li>
          <li><strong style={{ color: '#f1f5f9' }}>Paste, Confirm Permission &amp; Analyze:</strong> Paste the link above, confirm the content permission check, and click <em>Analyze</em>.</li>
          <li><strong style={{ color: '#f1f5f9' }}>Select Quality &amp; Save:</strong> Choose a format permitted by your active tier and click <em>Download</em>.</li>
        </ol>

        <h3 style={{ fontSize: '1.25rem', fontWeight: '700', color: '#38bdf8', marginTop: '28px', marginBottom: '12px' }}>
          Key Capabilities
        </h3>
        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(260px, 1fr))', gap: '16px', marginTop: '16px', marginBottom: '28px' }}>
          <div style={{ background: 'rgba(255, 255, 255, 0.04)', padding: '16px', borderRadius: '12px', border: '1px solid rgba(255, 255, 255, 0.06)' }}>
            <h4 style={{ color: '#fff', fontSize: '1rem', fontWeight: '700', marginBottom: '6px', display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Zap size={16} color="#38bdf8" /> Plan-Tiered Quality Support
            </h4>
            <p style={{ color: '#94a3b8', fontSize: '0.85rem', margin: 0, lineHeight: '1.5' }}>
              Free tiers support up to 720p while paid tiers unlock up to 1080p or 4K when provided by YouTube.
            </p>
          </div>
          <div style={{ background: 'rgba(255, 255, 255, 0.04)', padding: '16px', borderRadius: '12px', border: '1px solid rgba(255, 255, 255, 0.06)' }}>
            <h4 style={{ color: '#fff', fontSize: '1rem', fontWeight: '700', marginBottom: '6px', display: 'flex', alignItems: 'center', gap: '8px' }}>
              <ShieldCheck size={16} color="#34d399" /> Signed Proxy Delivery
            </h4>
            <p style={{ color: '#94a3b8', fontSize: '0.85rem', margin: 0, lineHeight: '1.5' }}>
              Media delivery uses short-lived HMAC-signed stream endpoints tied to your verified session and quota.
            </p>
          </div>
          <div style={{ background: 'rgba(255, 255, 255, 0.04)', padding: '16px', borderRadius: '12px', border: '1px solid rgba(255, 255, 255, 0.06)' }}>
            <h4 style={{ color: '#fff', fontSize: '1rem', fontWeight: '700', marginBottom: '6px', display: 'flex', alignItems: 'center', gap: '8px' }}>
              <CheckCircle2 size={16} color="#818cf8" /> Permitted Content Rule
            </h4>
            <p style={{ color: '#94a3b8', fontSize: '0.85rem', margin: 0, lineHeight: '1.5' }}>
              Restricted strictly to user-owned uploads, Creative Commons content, or explicit rightsholder authorization.
            </p>
          </div>
        </div>

        {/* Internal Cross-Linking Section */}
        <h3 style={{ fontSize: '1.15rem', fontWeight: '700', color: '#fff', marginTop: '32px', marginBottom: '14px' }}>
          Related SaveZonix Utilities
        </h3>
        <div style={{ display: 'flex', gap: '12px', flexWrap: 'wrap' }}>
          <button
            onClick={() => onNavigate('/youtube-to-mp3')}
            style={{ background: 'rgba(56, 189, 248, 0.12)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#38bdf8', padding: '10px 18px', borderRadius: '10px', fontSize: '0.9rem', fontWeight: '600', cursor: 'pointer', display: 'inline-flex', alignItems: 'center', gap: '8px' }}
          >
            <span>YouTube to MP3 Audio</span> <ArrowRight size={14} />
          </button>
          <button
            onClick={() => onNavigate('/playlist-downloader')}
            style={{ background: 'rgba(129, 140, 248, 0.12)', border: '1px solid rgba(129, 140, 248, 0.3)', color: '#818cf8', padding: '10px 18px', borderRadius: '10px', fontSize: '0.9rem', fontWeight: '600', cursor: 'pointer', display: 'inline-flex', alignItems: 'center', gap: '8px' }}
          >
            <span>YouTube Playlist Tool</span> <ArrowRight size={14} />
          </button>
        </div>
      </article>
    </div>
  );
}
