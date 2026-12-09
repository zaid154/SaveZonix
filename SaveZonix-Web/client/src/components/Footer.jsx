import React from 'react';

export default function Footer({ privateMode = true, user = null, onOpenAdmin, onOpenLegal, onNavigate }) {
  const isLockedGuest = Boolean(privateMode && !user);

  const handleNav = (path, e) => {
    if (e) e.preventDefault();
    if (onNavigate) {
      onNavigate(path);
    } else {
      window.location.href = path;
    }
  };

  return (
    <footer className="site-footer">
      <div className="footer-inner">
        {/* 4 Columns Grid */}
        <div className="footer-grid">
          {/* Column 1: Brand & E-E-A-T */}
          <div>
            <div style={{ display: 'flex', alignItems: 'center', gap: '10px', marginBottom: '14px' }}>
              <img src="/logo.png" alt="SaveZonix" style={{ width: '28px', height: '28px', borderRadius: '6px' }} />
              <span style={{ fontSize: '18px', fontWeight: '800', color: '#f8fafc' }}>
                Save<span style={{ color: '#38bdf8' }}>Zonix</span>
              </span>
            </div>
            <p style={{ fontSize: '13px', color: '#94a3b8', lineHeight: '1.6', margin: '0 0 16px 0' }}>
              YouTube video &amp; MP3 audio utility with plan-based quotas and a local companion extension for permitted non-DRM streams.
            </p>
            {privateMode ? (
              <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '6px 12px', background: 'rgba(245, 158, 11, 0.12)', border: '1px solid rgba(245, 158, 11, 0.35)', borderRadius: '8px', fontSize: '12px', color: '#fbbf24', fontWeight: '700' }}>
                Private project. Not for public use.
              </div>
            ) : (
              <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '4px 10px', background: 'rgba(16,185,129,0.1)', border: '1px solid rgba(16,185,129,0.3)', borderRadius: '20px', fontSize: '11.5px', color: '#34d399', fontWeight: '600' }}>
                <span style={{ width: '6px', height: '6px', borderRadius: '50%', background: '#10b981' }}></span>All Systems Operational
              </div>
            )}
          </div>

          {/* Column 2: Web Utilities (hidden for locked guests in private mode) */}
          {!isLockedGuest && (
            <div>
              <h4 style={{ fontSize: '13px', fontWeight: '800', textTransform: 'uppercase', letterSpacing: '0.8px', color: '#f8fafc', marginBottom: '16px' }}>
                Web Utilities
              </h4>
              <ul style={{ listStyle: 'none', padding: 0, margin: 0, display: 'flex', flexDirection: 'column', gap: '10px', fontSize: '13px' }}>
                <li>
                  <a href="/youtube-downloader" onClick={(e) => handleNav('/youtube-downloader', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    YouTube Video Utility
                  </a>
                </li>
                <li>
                  <a href="/youtube-to-mp3" onClick={(e) => handleNav('/youtube-to-mp3', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    YouTube to MP3 Audio
                  </a>
                </li>
                <li>
                  <a href="/playlist-downloader" onClick={(e) => handleNav('/playlist-downloader', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    YouTube Playlist Tool
                  </a>
                </li>
              </ul>
            </div>
          )}

          {/* Column 3: Company & Trust */}
          <div>
            <h4 style={{ fontSize: '13px', fontWeight: '800', textTransform: 'uppercase', letterSpacing: '0.8px', color: '#f8fafc', marginBottom: '16px' }}>
              Company &amp; Trust
            </h4>
            <ul style={{ listStyle: 'none', padding: 0, margin: 0, display: 'flex', flexDirection: 'column', gap: '10px', fontSize: '13px' }}>
              {(!privateMode && !isLockedGuest) && (
                <li>
                  <a href="/pricing" onClick={(e) => handleNav('/pricing', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    Subscription Plans &amp; Pricing
                  </a>
                </li>
              )}
              {user && (
                <li>
                  <a href="/dashboard" onClick={(e) => handleNav('/dashboard', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    User Dashboard &amp; Quota
                  </a>
                </li>
              )}
              {!isLockedGuest && (
                <li>
                  <a href="/about" onClick={(e) => handleNav('/about', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                    About SaveZonix
                  </a>
                </li>
              )}
              <li>
                <a href="/contact" onClick={(e) => handleNav('/contact', e)} style={{ color: '#94a3b8', textDecoration: 'none' }}>
                  Contact &amp; Support
                </a>
              </li>
              <li>
                <a href="mailto:savezonix@gmail.com" style={{ color: '#38bdf8', fontWeight: '600', textDecoration: 'none' }}>
                  savezonix@gmail.com
                </a>
              </li>
            </ul>
          </div>

          {/* Column 4: Legal & Policies */}
          <div>
            <h4 style={{ fontSize: '13px', fontWeight: '800', textTransform: 'uppercase', letterSpacing: '0.8px', color: '#f8fafc', marginBottom: '16px' }}>
              Legal &amp; Compliance
            </h4>
            <ul style={{ listStyle: 'none', padding: 0, margin: 0, display: 'flex', flexDirection: 'column', gap: '10px', fontSize: '13px' }}>
              <li>
                <button onClick={() => onOpenLegal('privacy')} style={{ background: 'none', border: 'none', padding: 0, color: '#94a3b8', fontSize: '13px', cursor: 'pointer', textAlign: 'left' }}>
                  Privacy Policy
                </button>
              </li>
              <li>
                <button onClick={() => onOpenLegal('terms')} style={{ background: 'none', border: 'none', padding: 0, color: '#94a3b8', fontSize: '13px', cursor: 'pointer', textAlign: 'left' }}>
                  Terms of Service
                </button>
              </li>
              <li>
                <button onClick={() => onOpenLegal('refund')} style={{ background: 'none', border: 'none', padding: 0, color: '#94a3b8', fontSize: '13px', cursor: 'pointer', textAlign: 'left' }}>
                  Refund &amp; Cancellation Policy
                </button>
              </li>
              <li>
                <button onClick={() => onOpenLegal('dmca')} style={{ background: 'none', border: 'none', padding: 0, color: '#94a3b8', fontSize: '13px', cursor: 'pointer', textAlign: 'left' }}>
                  Copyright &amp; Takedown Policy
                </button>
              </li>
              <li>
                <button onClick={() => onOpenLegal('disclaimer')} style={{ background: 'none', border: 'none', padding: 0, color: '#94a3b8', fontSize: '13px', cursor: 'pointer', textAlign: 'left' }}>
                  Legal Disclaimer
                </button>
              </li>
            </ul>
          </div>
        </div>

        {/* Seller Info & Grievance Officer Disclosure (India Consumer / DPDP Compliance) */}
        <div style={{ borderTop: '1px solid #1e293b', paddingTop: '16px', marginBottom: '16px', display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(260px, 1fr))', gap: '14px', fontSize: '11.5px', color: '#94a3b8', lineHeight: '1.6' }}>
          <div>
            <strong style={{ color: '#e2e8f0' }}>Operator &amp; Billing Status:</strong><br />
            Operator: SaveZonix Project (Private Beta — not open for commercial public sales)<br />
            Jurisdiction: India • Registered entity &amp; GST details published prior to live billing<br />
            Contact: Support handled electronically via email during Private Mode
          </div>
          <div>
            <strong style={{ color: '#e2e8f0' }}>Grievance &amp; Compliance Desk:</strong><br />
            Designated Contact: SaveZonix Compliance &amp; Grievance Desk<br />
            Support / Grievance Email: <a href="mailto:savezonix@gmail.com" style={{ color: '#38bdf8', textDecoration: 'none' }}>savezonix@gmail.com</a><br />
            SLA: Acknowledge within 48 hours; resolve within 30 days
          </div>
        </div>

        {/* Honest Technical & Content Compliance Notice */}
        <div style={{ borderTop: '1px solid #1e293b', paddingTop: '16px', marginBottom: '18px' }}>
          <p style={{ fontSize: '11.5px', lineHeight: '1.6', color: '#64748b', margin: 0 }}>
            <strong style={{ color: '#94a3b8' }}>Technical &amp; Usage Notice:</strong> SaveZonix does not host a media catalog. For web requests, SaveZonix processes eligible YouTube URLs and may temporarily relay streams or perform ephemeral FFmpeg muxing on our backend without archiving files. Users may only save content they own, have written permission to use, or that carries a valid open license (such as Creative Commons). Circumventing DRM (Widevine, FairPlay, PlayReady) is strictly prohibited.
          </p>
        </div>

        {/* Bottom Sub-Footer */}
        <div className="footer-bottom-row" style={{ borderTop: '1px solid #1e293b', paddingTop: '20px', display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: '14px', fontSize: '12px', color: '#64748b' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '12px', flexWrap: 'wrap' }}>
            <span>© 2026 SaveZonix. All rights reserved. YouTube Video &amp; Audio Utility.</span>
            <span style={{ display: 'inline-flex', alignItems: 'center', gap: '6px', padding: '2px 8px', background: 'rgba(56, 189, 248, 0.1)', border: '1px solid rgba(56, 189, 248, 0.3)', borderRadius: '12px', fontSize: '11px', color: '#38bdf8', fontWeight: '700', fontFamily: 'monospace' }}>
              <span style={{ width: '6px', height: '6px', borderRadius: '50%', background: '#38bdf8', display: 'inline-block' }}></span>Web Cloud v2.5.4
            </span>
          </div>
        </div>
      </div>
    </footer>
  );
}
