import React, { useState } from 'react';

export default function FAQ({ appConfig }) {
  const [openIdx, setOpenIdx] = useState(0);
  const freeDailyLimit = appConfig?.guestDailyLimit || appConfig?.freeDailyLimit || 3;
  const freeMaxQuality = appConfig?.guestMaxQuality || appConfig?.freeMaxQuality || '720p';

  const faqs = [
    {
      q: 'What video and audio formats are supported on the website?',
      a: `SaveZonix supports permitted YouTube videos, Shorts, and playlists. Free and guest tiers allow up to ${freeDailyLimit} downloads per day at up to ${freeMaxQuality} resolution, while paid plans allow higher daily limits and up to 4K or 320kbps MP3 audio where available.`
    },
    {
      q: 'How do I convert YouTube videos to MP3 audio?',
      a: 'Paste an eligible YouTube link into the input box, confirm usage permission, click Analyze, and select an audio option matching your plan bitrate allowance.'
    },
    {
      q: 'Are Instagram, TikTok, Facebook, or Vimeo supported on the website?',
      a: 'No. The SaveZonix web app only resolves eligible YouTube URLs. The unpacked browser companion extension offers best-effort detection for non-DRM streams on pages where you have permission to save media.'
    },
    {
      q: 'How does YouTube Playlist downloading work?',
      a: 'On eligible paid plans, switch to the Playlist Studio tab, paste a YouTube playlist URL (containing list=...), click Load Playlist, and queue tracks within your plan playlist limit.'
    },
    {
      q: 'What is the free plan quota?',
      a: `When public mode is enabled, the free plan provides up to ${freeDailyLimit} downloads daily at up to ${freeMaxQuality} quality. In private access mode, an authorized login is required.`
    },
    {
      q: 'What data is stored when I use SaveZonix?',
      a: 'We collect account profile data you submit during signup, operational download telemetry (platform, quality, format, timestamp, and hashed IP/counters for quota enforcement), and payment references for paid orders. Please review our Privacy Policy for exact details.'
    },
    {
      q: 'What devices and operating systems are supported?',
      a: 'SaveZonix runs in modern web browsers across Windows, macOS, Linux, Android, and iOS. The unpacked companion extension targets Chromium desktop browsers (Chrome, Edge, Brave).'
    },
    {
      q: 'How do I add the Chrome Extension after installing the Windows desktop app?',
      a: 'Because Chrome blocks silent side-loading of non-Store extensions, load it once in 20 seconds: open chrome://extensions, turn ON Developer mode (top-right), click Load unpacked (top-left), paste %LocalAppData%\\Programs\\SaveZonix\\Extension (already installed by Setup) and select the folder, then pin SaveZonix and click Chrome Extension Setup -> Sync Browser Bridge in the desktop app.'
    },
    {
      q: 'Does SaveZonix host videos or mux streams on the server?',
      a: 'SaveZonix does not host a media catalog. Standard progressive streams can be delivered directly or through signed proxy endpoints, while combined high-definition formats may be temporarily muxed using FFmpeg on the backend before streaming to your device.'
    },
    {
      q: 'What speed limits apply to downloads?',
      a: 'Available download speeds depend on origin CDN availability, network conditions, and the thread priority configured for your plan tier.'
    },
    {
      q: 'What content am I allowed to download?',
      a: 'You may only use SaveZonix for content you own, Creative Commons licensed media, public-domain works, or media for which you hold explicit written permission from the rights holder. DRM circumvention is prohibited.'
    }
  ];

  // Schema.org FAQPage Structured Data
  const faqSchema = {
    "@context": "https://schema.org",
    "@type": "FAQPage",
    "mainEntity": faqs.map(f => ({
      "@type": "Question",
      "name": f.q,
      "acceptedAnswer": {
        "@type": "Answer",
        "text": f.a
      }
    }))
  };

  return (
    <section className="section-container" id="faq">
      {/* Inline FAQPage JSON-LD Schema for Google Rich Snippets */}
      <script
        type="application/ld+json"
        dangerouslySetInnerHTML={{ __html: JSON.stringify(faqSchema) }}
      />

      <div className="section-header">
        <span className="section-tag">FREQUENTLY ASKED QUESTIONS</span>
        <h2 className="section-title">Everything You Need to Know</h2>
        <p className="section-desc">Got questions about performance, limits, formats, or security? We have answers.</p>
      </div>

      <div className="faq-container" style={{ margin: '0 auto', display: 'flex', flexDirection: 'column', gap: '12px', maxWidth: '880px' }}>
        {faqs.map((f, i) => {
          const isOpen = openIdx === i;
          return (
            <div
              key={i}
              onClick={() => setOpenIdx(isOpen ? null : i)}
              className="faq-item"
              style={{
                background: '#0a0f1d',
                border: '1px solid',
                borderColor: isOpen ? '#38bdf8' : '#1e293b',
                borderRadius: '12px',
                cursor: 'pointer',
                transition: 'border-color 0.2s ease',
                padding: '16px 20px',
                minHeight: '44px'
              }}
            >
              <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', minHeight: '36px' }}>
                <h3 className="faq-question" style={{ fontWeight: '700', fontSize: '1.02rem', color: isOpen ? '#38bdf8' : '#f8fafc', margin: 0, paddingRight: '12px', lineHeight: '1.4' }}>
                  {f.q}
                </h3>
                <span style={{ fontSize: '20px', color: isOpen ? '#38bdf8' : '#64748b', fontWeight: 'bold', flexShrink: 0 }}>
                  {isOpen ? '−' : '+'}
                </span>
              </div>
              {isOpen && (
                <p className="faq-answer" style={{ marginTop: '14px', marginBottom: 0, color: '#94a3b8', lineHeight: '1.7', fontSize: '0.94rem' }}>
                  {f.a}
                </p>
              )}
            </div>
          );
        })}
      </div>
    </section>
  );
}
