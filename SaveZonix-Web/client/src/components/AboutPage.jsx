import React, { useEffect } from 'react';
import SEOHead from './SEOHead';
import { Shield, Zap, Lock, Globe, Server, HeartHandshake } from 'lucide-react';

export default function AboutPage({ onNavigate }) {
  useEffect(() => {
    window.scrollTo(0, 0);
  }, []);

  const schema = {
    "@context": "https://schema.org",
    "@type": "AboutPage",
    "name": "About SaveZonix — YouTube Video & Audio Utility",
    "url": "https://savezonix-pro.vercel.app/about",
    "description": "Learn about SaveZonix, our YouTube stream utility architecture, data handling, and usage policies.",
    "publisher": {
      "@type": "Organization",
      "name": "SaveZonix",
      "url": "https://savezonix-pro.vercel.app/",
      "logo": "https://savezonix-pro.vercel.app/logo.png"
    }
  };

  return (
    <div className="legal-page-container" style={{ maxWidth: '1000px', margin: '0 auto', padding: '40px 16px 80px' }}>
      <SEOHead
        title="About Us — SaveZonix Media Utility"
        description="Learn about SaveZonix: supported YouTube capabilities, plan tiers, data privacy practices, and content permission rules."
        canonical="https://savezonix-pro.vercel.app/about"
        schema={schema}
      />

      <div style={{ marginBottom: '36px', textAlign: 'center' }}>
        <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '5px 14px', borderRadius: '20px', background: 'rgba(56, 189, 248, 0.1)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#38bdf8', fontSize: '12px', fontWeight: '700', marginBottom: '14px' }}>
          ABOUT SAVEZONIX
        </div>
        <h1 style={{ fontSize: 'clamp(2rem, 3.5vw, 2.6rem)', fontWeight: '800', color: '#fff', marginBottom: '14px' }}>
          Built for Permitted YouTube Archiving &amp; Clarity
        </h1>
        <p style={{ color: '#94a3b8', maxWidth: '680px', margin: '0 auto', fontSize: '1rem', lineHeight: '1.6' }}>
          SaveZonix is a web utility and local Chromium companion for saving permitted Creative Commons or user-owned YouTube media streams within plan limits.
        </p>
      </div>

      <div style={{ display: 'flex', flexDirection: 'column', gap: '28px' }}>
        {/* Mission Card */}
        <div style={{ background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.8) 0%, rgba(10, 15, 29, 0.95) 100%)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '18px', padding: '32px', backdropFilter: 'blur(16px)' }}>
          <h2 style={{ fontSize: '1.4rem', fontWeight: '800', color: '#38bdf8', marginBottom: '14px', display: 'flex', alignItems: 'center', gap: '10px' }}>
            <Globe size={22} /> Our Purpose
          </h2>
          <p style={{ color: '#cbd5e1', lineHeight: '1.7', fontSize: '0.96rem', marginBottom: '16px' }}>
            <strong>SaveZonix</strong> provides creators, researchers, educators, and account holders with a straightforward browser utility to archive their own or Creative Commons licensed YouTube videos and audio tracks.
          </p>
          <p style={{ color: '#94a3b8', lineHeight: '1.7', fontSize: '0.94rem' }}>
            We aim to be transparent about technical limits, quota rules, and data collection. Please see our Privacy Policy for exact details on operational telemetry, usage counters, and retention periods.
          </p>
        </div>

        {/* 3 Pillars */}
        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(280px, 1fr))', gap: '20px' }}>
          <div style={{ background: 'rgba(255, 255, 255, 0.03)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '24px' }}>
            <div style={{ width: '42px', height: '42px', borderRadius: '10px', background: 'rgba(16, 185, 129, 0.15)', border: '1px solid rgba(16, 185, 129, 0.35)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#34d399', marginBottom: '14px' }}>
              <Lock size={20} />
            </div>
            <h3 style={{ color: '#fff', fontSize: '1.1rem', fontWeight: '700', marginBottom: '8px' }}>Minimal Data &amp; Retention</h3>
            <p style={{ color: '#94a3b8', fontSize: '0.88rem', lineHeight: '1.6', margin: 0 }}>
              We only collect account details and essential download quota counters needed to enforce daily limits, secure sessions, and keep abuse logs hashed with automatic retention expiry.
            </p>
          </div>

          <div style={{ background: 'rgba(255, 255, 255, 0.03)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '24px' }}>
            <div style={{ width: '42px', height: '42px', borderRadius: '10px', background: 'rgba(56, 189, 248, 0.15)', border: '1px solid rgba(56, 189, 248, 0.35)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#38bdf8', marginBottom: '14px' }}>
              <Zap size={20} />
            </div>
            <h3 style={{ color: '#fff', fontSize: '1.1rem', fontWeight: '700', marginBottom: '8px' }}>Direct &amp; Proxied Delivery</h3>
            <p style={{ color: '#94a3b8', fontSize: '0.88rem', lineHeight: '1.6', margin: 0 }}>
              Depending on stream format and whether audio/video muxing is required, streams are resolved securely and transferred either directly or through signed backend proxies.
            </p>
          </div>

          <div style={{ background: 'rgba(255, 255, 255, 0.03)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '24px' }}>
            <div style={{ width: '42px', height: '42px', borderRadius: '10px', background: 'rgba(129, 140, 248, 0.15)', border: '1px solid rgba(129, 140, 248, 0.35)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#818cf8', marginBottom: '14px' }}>
              <Shield size={20} />
            </div>
            <h3 style={{ color: '#fff', fontSize: '1.1rem', fontWeight: '700', marginBottom: '8px' }}>Permitted Content Policy</h3>
            <p style={{ color: '#94a3b8', fontSize: '0.88rem', lineHeight: '1.6', margin: 0 }}>
              SaveZonix does not decrypt DRM-protected media or host copyrighted libraries. Users may only process Creative Commons content or media for which they hold permission.
            </p>
          </div>
        </div>

        {/* Back Button */}
        <div style={{ textAlign: 'center', marginTop: '20px' }}>
          <button
            onClick={() => onNavigate('/')}
            style={{ background: 'rgba(56, 189, 248, 0.15)', border: '1px solid rgba(56, 189, 248, 0.35)', color: '#38bdf8', padding: '10px 24px', borderRadius: '10px', fontSize: '0.92rem', fontWeight: '700', cursor: 'pointer' }}
          >
            ← Back to Home Page &amp; Downloader
          </button>
        </div>
      </div>
    </div>
  );
}
