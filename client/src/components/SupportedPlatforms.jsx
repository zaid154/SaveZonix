import React from 'react';
import { Video, Puzzle, ShieldCheck } from 'lucide-react';

export default function SupportedPlatforms() {
  return (
    <section className="section-container" id="supported-platforms" style={{ padding: '60px 16px' }}>
      <div className="section-header" style={{ textAlign: 'center', marginBottom: '40px' }}>
        <span className="section-tag" style={{ display: 'inline-block', padding: '4px 12px', borderRadius: '20px', background: 'rgba(56, 189, 248, 0.1)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#38bdf8', fontSize: '12px', fontWeight: '700', textTransform: 'uppercase', marginBottom: '10px' }}>
          SUPPORTED SOURCES
        </span>
        <h2 className="section-title" style={{ fontSize: 'clamp(1.8rem, 3.5vw, 2.4rem)', fontWeight: '800', color: '#fff', marginBottom: '12px' }}>
          Supported Platform &amp; Companion Scope
        </h2>
        <p className="section-desc" style={{ color: '#94a3b8', maxWidth: '680px', margin: '0 auto', fontSize: '0.98rem', lineHeight: '1.6' }}>
          The web downloader processes supported YouTube URLs only. Other platforms are not supported on the website backend.
        </p>
      </div>

      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(300px, 1fr))', gap: '24px', maxWidth: '1040px', margin: '0 auto' }}>
        {/* Website Support: YouTube Only */}
        <div
          className="platform-card"
          style={{
            background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.85) 0%, rgba(10, 15, 29, 0.95) 100%)',
            border: '1px solid rgba(239, 68, 68, 0.35)',
            borderRadius: '16px',
            padding: '28px',
            backdropFilter: 'blur(16px)',
            display: 'flex',
            flexDirection: 'column',
            gap: '14px'
          }}
        >
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', gap: '8px' }}>
            <div style={{ width: '44px', height: '44px', borderRadius: '12px', background: 'rgba(239, 68, 68, 0.12)', border: '1px solid rgba(239, 68, 68, 0.35)', display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
              <Video size={24} color="#ef4444" />
            </div>
            <span style={{ fontSize: '0.72rem', fontWeight: '800', color: '#ef4444', background: 'rgba(239, 68, 68, 0.12)', border: '1px solid rgba(239, 68, 68, 0.35)', padding: '3px 10px', borderRadius: '6px' }}>
              WEB DOWNLOADER • YOUTUBE ONLY
            </span>
          </div>
          <div>
            <h3 style={{ color: '#fff', fontSize: '1.2rem', fontWeight: '700', margin: '0 0 8px 0' }}>YouTube (Web App)</h3>
            <p style={{ color: '#94a3b8', fontSize: '0.9rem', margin: 0, lineHeight: '1.6' }}>
              Resolves eligible public YouTube videos, Shorts, and playlists according to your account plan quota and quality cap (up to 720p on Free or up to 4K / MP3 on paid plans, subject to YouTube stream availability).
            </p>
          </div>
          <div style={{ fontSize: '0.8rem', color: '#64748b', display: 'flex', alignItems: 'center', gap: '6px', marginTop: 'auto' }}>
            <ShieldCheck size={14} color="#38bdf8" /> Instagram, TikTok, Facebook, X, Vimeo &amp; Dailymotion are not supported on the website.
          </div>
        </div>

        {/* Dedicated Companion Extension Scope */}
        <div
          className="platform-card"
          style={{
            background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.85) 0%, rgba(10, 15, 29, 0.95) 100%)',
            border: '1px solid rgba(56, 189, 248, 0.3)',
            borderRadius: '16px',
            padding: '28px',
            backdropFilter: 'blur(16px)',
            display: 'flex',
            flexDirection: 'column',
            gap: '14px'
          }}
        >
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', gap: '8px' }}>
            <div style={{ width: '44px', height: '44px', borderRadius: '12px', background: 'rgba(56, 189, 248, 0.12)', border: '1px solid rgba(56, 189, 248, 0.35)', display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
              <Puzzle size={24} color="#38bdf8" />
            </div>
            <span style={{ fontSize: '0.72rem', fontWeight: '800', color: '#38bdf8', background: 'rgba(56, 189, 248, 0.12)', border: '1px solid rgba(56, 189, 248, 0.35)', padding: '3px 10px', borderRadius: '6px' }}>
              LOCAL COMPANION EXTENSION
            </span>
          </div>
          <div>
            <h3 style={{ color: '#fff', fontSize: '1.2rem', fontWeight: '700', margin: '0 0 8px 0' }}>
              Extension: best-effort, non-DRM, permitted content
            </h3>
            <p style={{ color: '#94a3b8', fontSize: '0.9rem', margin: 0, lineHeight: '1.6' }}>
              The local unpacked browser extension inspects HTML5/HLS/MP4 media playback strictly on a best-effort basis inside your browser. It does not bypass DRM/encryption and must only be used for Creative Commons, your own content, or content you have explicit permission to save.
            </p>
          </div>
        </div>
      </div>
    </section>
  );
}
