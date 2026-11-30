import React, { useEffect } from 'react';
import SEOHead from './SEOHead';

export default function LegalPage({ type = 'privacy', onNavigate }) {
  useEffect(() => {
    window.scrollTo(0, 0);
  }, [type]);

  const policies = {
    privacy: {
      title: 'Privacy Policy',
      tag: 'DPDP ACT 2023 • DATA PROTECTION',
      date: 'November 28, 2026',
      content: (
        <>
          <p className="legal-lead">
            This Privacy Policy explains how <strong>SaveZonix Project</strong> ("SaveZonix", "we", "our") collects, uses, retains, and protects personal data under India's Digital Personal Data Protection Act, 2023 (DPDP Act). Policy Version: <code>2026-11-28</code>.
          </p>

          <section className="legal-block">
            <h3>1. Age Eligibility (18+ Only)</h3>
            <p>
              SaveZonix is strictly intended for individuals aged <strong>18 years or older</strong>. Individuals under 18 years of age are not permitted to create accounts, purchase passes, or submit personal data on this platform.
            </p>
          </section>

          <section className="legal-block">
            <h3>2. Personal &amp; Operational Data We Collect</h3>
            <ul>
              <li><strong>Account Data:</strong> Full name, email address, bcrypt password hash (if password auth is used), optional Google OAuth subject ID, and explicit consent timestamps/version (<code>ageAndTermsAccepted</code>, optional <code>marketingOptIn</code>).</li>
              <li><strong>Minimized Download Telemetry:</strong> Platform (e.g., YouTube), requested quality, format, status, download type, timestamp, and an <strong>HMAC-SHA256 hashed IP address</strong> for daily quota enforcement and abuse prevention. We do <strong>not</strong> store raw media URLs, video titles, thumbnails, filenames, or raw browser User-Agent strings in database logs.</li>
              <li><strong>Payment Records:</strong> If paid mode is enabled, Razorpay order ID, payment ID, payment mode (<code>test</code> or <code>live</code>), plan name, currency (INR), amount, and status. Card/UPI credentials are handled directly by Razorpay and never stored on our servers.</li>
              <li><strong>Support &amp; Feedback Submissions:</strong> Information you voluntarily provide via contact or feedback forms.</li>
            </ul>
          </section>

          <section className="legal-block">
            <h3>3. Cookies &amp; Analytics</h3>
            <p>
              SaveZonix does <strong>not</strong> load Google Analytics (GA4), advertising pixels, or third-party tracking cookies. Browser <code>localStorage</code> is used strictly for essential authentication tokens (<code>savezonix_token</code>, cached user profile) and client session quota state.
            </p>
          </section>

          <section className="legal-block">
            <h3>4. Data Retention Schedule</h3>
            <p>Operational records are automatically expired via MongoDB TTL indexes according to the following schedule:</p>
            <ul>
              <li><strong>Usage Logs (<code>UsageLog</code>):</strong> 30 days (configurable via environment policy)</li>
              <li><strong>Download History (<code>DownloadHistory</code>):</strong> 30 days (configurable via environment policy)</li>
              <li><strong>Admin Audit Logs (<code>AuditLog</code>):</strong> 90 days (configurable via environment policy)</li>
              <li><strong>Feedback &amp; Contact Messages (<code>Feedback</code> / <code>ContactMessage</code>):</strong> 90 days (configurable via environment policy)</li>
              <li><strong>Payment Records:</strong> Retained as required for accounting and tax compliance. If you delete your account, your name and email are anonymized on payment records while statutory transaction amounts and order IDs are preserved.</li>
            </ul>
          </section>

          <section className="legal-block">
            <h3>5. Hosting, Storage Region &amp; Vendors</h3>
            <ul>
              <li><strong>Database Hosting:</strong> MongoDB Atlas cloud cluster (region configured per active deployment environment)</li>
              <li><strong>Service Providers:</strong> MongoDB Atlas (database storage), Vercel / backend hosting provider (application runtime), SMTP / Brevo (OTP and support emails), Google OAuth (optional sign-in), and Razorpay (payments when live mode is active).</li>
              <li>We do not sell personal data or share it with ad networks.</li>
            </ul>
          </section>

          <section className="legal-block">
            <h3>6. Your Rights Under DPDP Act, 2023</h3>
            <ul>
              <li><strong>Access &amp; Portability:</strong> Export a machine-readable JSON copy of your profile, minimized download history, payment receipts, and feedback from <em>Dashboard → Security &amp; Privacy → Download My Data</em>.</li>
              <li><strong>Correction:</strong> Update your display name directly inside <em>Dashboard → Security &amp; Privacy</em>.</li>
              <li><strong>Erasure:</strong> Permanently delete your account, usage logs, and download history from <em>Dashboard → Security &amp; Privacy</em> using password or email OTP verification.</li>
              <li><strong>Consent Withdrawal &amp; Breach Notice:</strong> Email <a href="mailto:savezonix@gmail.com">savezonix@gmail.com</a> to withdraw optional marketing consent. In the event of a verified personal data breach, affected users and relevant authorities are notified within 72 hours.</li>
            </ul>
          </section>

          <section className="legal-block">
            <h3>7. Grievance Officer &amp; Data Fiduciary Contact</h3>
            <div className="legal-contact-card" style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '6px' }}>
              <div><strong>Operator / Data Fiduciary:</strong> SaveZonix Project (Private Beta — formal commercial entity details published prior to public launch)</div>
              <div><strong>Grievance Desk:</strong> SaveZonix Compliance &amp; Grievance Desk</div>
              <div><strong>Jurisdiction:</strong> India (Registered office address published prior to public billing)</div>
              <div><strong>Email:</strong> <a href="mailto:savezonix@gmail.com">savezonix@gmail.com</a></div>
              <div><strong>Grievance SLA:</strong> Acknowledged within 48 hours; resolved within 30 days.</div>
            </div>
          </section>
        </>
      )
    },
    terms: {
      title: 'Terms of Service',
      tag: 'TERMS & CONDITIONS',
      date: 'November 28, 2026',
      content: (
        <>
          <p className="legal-lead">
            These Terms of Service form a binding agreement between you and <strong>SaveZonix Project</strong> ("SaveZonix") governing your access to the SaveZonix website and optional unpacked browser companion extension.
          </p>

          <section className="legal-block">
            <h3>1. Eligibility (18+ Only)</h3>
            <p>
              You represent and warrant that you are at least <strong>18 years of age</strong> and legally competent to enter into a binding contract under Indian law.
            </p>
          </section>

          <section className="legal-block">
            <h3>2. Permitted Content &amp; User Responsibility</h3>
            <p>
              You may only use SaveZonix to process or download media that you own, hold explicit written authorization from the copyright owner to save, or that is published under a permissive open license (such as Creative Commons or Public Domain). Before resolving streams on the website, you must confirm ownership/permission or verifiable Creative Commons eligibility. You remain solely responsible for complying with applicable copyright laws and origin platform terms.
            </p>
          </section>

          <section className="legal-block">
            <h3>3. Strictly Prohibited Activities (Anti-Piracy &amp; Anti-DRM)</h3>
            <p>
              SaveZonix does <strong>not</strong> decrypt, bypass, or circumvent any Digital Rights Management (DRM) or Technological Protection Measures (such as Widevine, FairPlay, PlayReady, or HDCP). Commercial piracy, bulk scraping, automated abuse, and unauthorized redistribution of copyrighted material are strictly prohibited.
            </p>
          </section>

          <section className="legal-block">
            <h3>4. Technical Architecture Disclosure</h3>
            <p>
              SaveZonix does not maintain a public media library or host video archives. For web downloads, the backend fetches stream metadata for supported YouTube URLs and may temporarily relay signed stream responses or run ephemeral FFmpeg audio/video muxing in memory/temp buffers solely to deliver your requested file. The optional unpacked Chrome companion extension performs best-effort local detection of non-DRM streams.
            </p>
          </section>

          <section className="legal-block">
            <h3>5. Plans, Quotas &amp; One-Time Billing</h3>
            <p>
              Paid VIP passes are strictly <strong>one-time fixed-duration passes</strong> with zero automatic recurring billing or auto-renewal. Usage limits follow active database plan configurations. In private access mode, checkout and public guest access are disabled.
            </p>
          </section>

          <section className="legal-block">
            <h3>6. Disclaimer &amp; Limitation of Liability</h3>
            <p>
              SaveZonix is provided "AS IS" and "AS AVAILABLE" without warranties of uninterrupted upstream availability. To the fullest extent permitted under law, SaveZonix's total aggregate liability arising out of or relating to the service is capped at the total fees actually paid by you to <strong>SaveZonix Project</strong> in the twelve (12) months immediately preceding the claim.
            </p>
          </section>

          <section className="legal-block">
            <h3>7. Governing Law &amp; Jurisdiction</h3>
            <p>
              These Terms are governed by the laws of <strong>India</strong>. Any disputes shall be subject to the exclusive jurisdiction of competent courts in <strong>India</strong>.
            </p>
          </section>
        </>
      )
    },
    refund: {
      title: 'Refund & Cancellation Policy',
      tag: 'BILLING & CANCELLATION',
      date: 'November 28, 2026',
      content: (
        <>
          <p className="legal-lead">
            This policy governs payments processed for VIP passes offered by <strong>SaveZonix Project</strong> on SaveZonix. Paid checkout remains disabled while Private Mode is active.
          </p>

          <section className="legal-block">
            <h3>1. One-Time Passes (No Auto-Renewal / Cancellation Needed)</h3>
            <p>
              All SaveZonix paid VIP plans are <strong>one-time purchases</strong> that expire automatically at the end of their pass duration (except Lifetime access). We do not enroll users in recurring subscriptions or auto-debits, so you never need to cancel to avoid future charges.
            </p>
          </section>

          <section className="legal-block">
            <h3>2. Refund Eligibility Window</h3>
            <p>
              Once live public billing is enabled, refund requests submitted within the applicable review window (at least 7 days from a live transaction, finalized prior to public launch) are honored ONLY if one of the following verified conditions applies:
            </p>
            <ul>
              <li>Duplicate charge or accidental multiple billing for the same pass.</li>
              <li>Verified service failure where paid features were not activated on your account and our support team cannot resolve the issue within 48 hours.</li>
            </ul>
            <p>
              Purchases tested while the gateway is in <strong>Demo / Test Mode</strong> do not charge real money and are ineligible for monetary refunds.
            </p>
          </section>

          <section className="legal-block">
            <h3>3. How to Request a Refund</h3>
            <p>
              Email <a href="mailto:savezonix@gmail.com">savezonix@gmail.com</a> from your registered account email with your Razorpay Order ID / Payment ID and reason promptly within the transaction review window. Approved refunds are credited back to the original payment method via Razorpay within 5–7 business days.
            </p>
          </section>

          <section className="legal-block">
            <h3>4. Grievance Escalation</h3>
            <div className="legal-contact-card" style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '6px' }}>
              <div><strong>Operator:</strong> SaveZonix Project • <strong>Billing Status:</strong> Public payments disabled in Private Mode (GST disclosure published prior to live billing)</div>
              <div><strong>Grievance Desk:</strong> SaveZonix Compliance &amp; Grievance Desk (<a href="mailto:savezonix@gmail.com">savezonix@gmail.com</a>)</div>
              <div><strong>SLA:</strong> Acknowledged within 48 hours; resolved within 30 days.</div>
            </div>
          </section>
        </>
      )
    },
    dmca: {
      title: 'Copyright & Takedown Policy',
      tag: 'INTELLECTUAL PROPERTY',
      date: 'November 28, 2026',
      content: (
        <>
          <p className="legal-lead">
            SaveZonix respects the intellectual property rights of creators and rights holders and acts promptly on valid takedown and abuse notices.
          </p>

          <section className="legal-block">
            <h3>1. No Hosted Media Catalog</h3>
            <p>
              SaveZonix does not host, index, upload, or maintain a library of third-party copyrighted videos or audio tracks. Any temporary relay or FFmpeg muxing performed by the web backend executes on-demand during an authorized user request without permanent content archival.
            </p>
          </section>

          <section className="legal-block">
            <h3>2. Submitting a Takedown / Compliance Notice</h3>
            <p>If you represent a rights holder and believe a link reference, endpoint, or account is being misused to infringe copyright, send a written notice containing:</p>
            <ul>
              <li>Authorized physical or electronic signature of the rights holder or agent.</li>
              <li>Clear identification of the copyrighted work and the specific URL/endpoint reference.</li>
              <li>Your full name, organization, phone number, and official contact email.</li>
              <li>A good-faith statement affirming unauthorized use and accuracy under penalty of perjury.</li>
            </ul>
          </section>

          <section className="legal-block">
            <h3>3. Designated Compliance &amp; Grievance Contact</h3>
            <div className="legal-contact-card" style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '6px' }}>
              <div><strong>Designated Contact / Grievance Desk:</strong> SaveZonix Compliance &amp; Grievance Desk</div>
              <div><strong>Email:</strong> <a href="mailto:savezonix@gmail.com">savezonix@gmail.com</a></div>
              <div><strong>Jurisdiction:</strong> India (Registered postal address published prior to public launch)</div>
            </div>
            <p style={{ marginTop: '10px', fontSize: '12px', color: '#64748b' }}>
              Copyright notices and complaints are acknowledged within 48 hours and resolved promptly (and within at most 30 days under Indian grievance rules). Repeat offenders are blocked.
            </p>
          </section>
        </>
      )
    },
    disclaimer: {
      title: 'Legal Disclaimer',
      tag: 'USAGE & LEGAL STATUS',
      date: 'November 28, 2026',
      content: (
        <>
          <p className="legal-lead">This disclaimer clarifies the independent status, technical behavior, and permitted usage boundaries of SaveZonix.</p>

          <section className="legal-block">
            <h3>1. Non-Affiliation Statement</h3>
            <p>
              SaveZonix is an independent software utility and is not affiliated with, endorsed by, or sponsored by YouTube, Google LLC, Meta Platforms, ByteDance, X Corp, Vimeo, or any third-party content platform. All trademarks belong to their respective owners.
            </p>
          </section>

          <section className="legal-block">
            <h3>2. Scope of Web App vs. Companion Extension</h3>
            <p>
              The SaveZonix website is restricted to YouTube URLs confirmed to be user-owned, Creative Commons licensed, or explicitly permitted. On the web backend, select high-definition formats may undergo temporary server-side relay or FFmpeg muxing without storing a media library. The unpacked Chromium extension provides best-effort detection for permitted non-DRM media streams.
            </p>
          </section>

          <section className="legal-block">
            <h3>3. User Compliance Responsibility</h3>
            <p>
              Users bear sole responsibility for complying with Indian copyright law, applicable local laws, and origin platform terms before downloading any content.
            </p>
          </section>
        </>
      )
    }
  };

  const currentKey = policies[type] ? type : 'privacy';
  const current = policies[currentKey];

  return (
    <div className="legal-page-container">
      <SEOHead
        title={`${current.title} — SaveZonix`}
        description={`${current.title} for SaveZonix — ${current.tag}.`}
        canonical={`https://savezonix-pro.vercel.app/${currentKey}`}
      />
      {/* Top Breadcrumb Header */}
      <div className="legal-header-wrapper">
        <div className="legal-breadcrumb">
          <button onClick={() => onNavigate('/')} className="breadcrumb-link">Home</button>
          <span>/</span>
          <span className="breadcrumb-current">Legal &amp; Policies</span>
          <span>/</span>
          <span className="breadcrumb-active">{current.title}</span>
        </div>

        <div className="legal-title-section">
          <span className="legal-tag">{current.tag}</span>
          <h1 className="legal-title">{current.title}</h1>
          <p className="legal-meta">Effective Date: {current.date} • SaveZonix Universal Engine</p>
        </div>
      </div>

      {/* Main Two-Column Layout */}
      <div className="legal-layout-grid">
        {/* Left Sticky Sidebar */}
        <aside className="legal-sidebar">
          <div className="sidebar-card">
            <h4 className="sidebar-heading">Legal Documents</h4>
            <nav className="sidebar-nav">
              <button
                onClick={() => onNavigate('/privacy')}
                className={`sidebar-link ${type === 'privacy' ? 'active' : ''}`}
              >Privacy Policy
              </button>
              <button
                onClick={() => onNavigate('/terms')}
                className={`sidebar-link ${type === 'terms' ? 'active' : ''}`}
              >Terms of Service
              </button>
              <button
                onClick={() => onNavigate('/refund')}
                className={`sidebar-link ${type === 'refund' ? 'active' : ''}`}
              >Refund &amp; Cancellation
              </button>
              <button
                onClick={() => onNavigate('/dmca')}
                className={`sidebar-link ${type === 'dmca' ? 'active' : ''}`}
              >Copyright &amp; Takedown
              </button>
              <button
                onClick={() => onNavigate('/disclaimer')}
                className={`sidebar-link ${type === 'disclaimer' ? 'active' : ''}`}
              >Legal Disclaimer
              </button>
            </nav>

            <div className="sidebar-contact-box">
              <p className="sidebar-contact-title">Have legal questions?</p>
              <a href="mailto:savezonix@gmail.com" className="sidebar-contact-email">
                savezonix@gmail.com
              </a>
            </div>

            <button onClick={() => onNavigate('/')} className="btn-back-home">
              ← Back to Main Website
            </button>
          </div>
        </aside>

        {/* Right Content Area */}
        <article className="legal-content-card">
          {current.content}
        </article>
      </div>
    </div>
  );
}
