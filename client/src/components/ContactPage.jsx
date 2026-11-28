import React, { useState, useEffect } from 'react';
import SEOHead from './SEOHead';
import { Mail, MessageSquare, ShieldAlert, Send, CheckCircle2, Clock } from 'lucide-react';

export default function ContactPage({ onNavigate }) {
  const [formData, setFormData] = useState({ name: '', email: '', subject: 'general', message: '', website: '' });
  const [isSubmitted, setIsSubmitted] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState('');
  const [submitResultMsg, setSubmitResultMsg] = useState('');

  useEffect(() => {
    window.scrollTo(0, 0);
  }, []);

  const handleSubmit = async (e) => {
    e.preventDefault();
    setSubmitError('');
    if (!formData.name.trim() || !formData.email.trim() || formData.message.trim().length < 5) {
      setSubmitError('Please fill in your name, valid email, and a message (at least 5 characters).');
      return;
    }

    setIsSubmitting(true);
    try {
      const res = await fetch('/api/contact', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(formData)
      });
      const data = await res.json().catch(() => ({}));
      if (!res.ok || !data.success) {
        throw new Error(data.message || data.error || `Submission failed (HTTP ${res.status})`);
      }
      setSubmitResultMsg(data.message || 'Your message has been received.');
      setIsSubmitted(true);
    } catch (err) {
      setSubmitError(err.message || 'Unable to send your message right now. Please try again or email savezonix@gmail.com.');
    } finally {
      setIsSubmitting(false);
    }
  };

  const schema = {
    "@context": "https://schema.org",
    "@type": "ContactPage",
    "name": "Contact SaveZonix Support & Compliance",
    "url": "https://savezonix-pro.vercel.app/contact",
    "description": "Get in touch with the SaveZonix technical support, DMCA compliance, and partnership team.",
    "mainEntity": {
      "@type": "Organization",
      "name": "SaveZonix",
      "email": "savezonix@gmail.com",
      "url": "https://savezonix-pro.vercel.app/"
    }
  };

  return (
    <div className="legal-page-container" style={{ maxWidth: '1000px', margin: '0 auto', padding: '40px 16px 80px' }}>
      <SEOHead
        title="Contact Us — SaveZonix Support, DMCA &amp; Feedback"
        description="Contact SaveZonix support for assistance, bug reports, feature requests, or DMCA compliance notices. Fast responses within 24-48 business hours."
        canonical="https://savezonix-pro.vercel.app/contact"
        schema={schema}
      />

      <div style={{ marginBottom: '36px', textAlign: 'center' }}>
        <div style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', padding: '5px 14px', borderRadius: '20px', background: 'rgba(56, 189, 248, 0.1)', border: '1px solid rgba(56, 189, 248, 0.3)', color: '#38bdf8', fontSize: '12px', fontWeight: '700', marginBottom: '14px' }}>
          GET IN TOUCH
        </div>
        <h1 style={{ fontSize: 'clamp(2rem, 3.5vw, 2.6rem)', fontWeight: '800', color: '#fff', marginBottom: '14px' }}>
          Contact SaveZonix Team
        </h1>
        <p style={{ color: '#94a3b8', maxWidth: '640px', margin: '0 auto', fontSize: '1rem', lineHeight: '1.6' }}>
          Have technical questions, troubleshooting inquiries, DMCA notifications, or partnership requests? We are here to help.
        </p>
      </div>

      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(320px, 1fr))', gap: '28px' }}>
        {/* Left Column: Direct Contacts */}
        <div style={{ display: 'flex', flexDirection: 'column', gap: '18px' }}>
          <div style={{ background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.8) 0%, rgba(10, 15, 29, 0.95) 100%)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '24px', backdropFilter: 'blur(16px)' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '12px', marginBottom: '12px' }}>
              <div style={{ width: '38px', height: '38px', borderRadius: '10px', background: 'rgba(56, 189, 248, 0.15)', border: '1px solid rgba(56, 189, 248, 0.3)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#38bdf8' }}>
                <Mail size={18} />
              </div>
              <h3 style={{ color: '#fff', fontSize: '1.05rem', fontWeight: '700', margin: 0 }}>Customer &amp; Technical Support</h3>
            </div>
            <p style={{ color: '#94a3b8', fontSize: '0.86rem', lineHeight: '1.6', margin: '0 0 10px 0' }}>
              For general help, download stream issues, extension guidance, or VIP tier billing questions.
            </p>
            <a href="mailto:savezonix@gmail.com" style={{ color: '#38bdf8', fontWeight: '700', fontSize: '0.92rem', textDecoration: 'none' }}>
              savezonix@gmail.com
            </a>
          </div>

          <div style={{ background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.8) 0%, rgba(10, 15, 29, 0.95) 100%)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '24px', backdropFilter: 'blur(16px)' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '12px', marginBottom: '12px' }}>
              <div style={{ width: '38px', height: '38px', borderRadius: '10px', background: 'rgba(239, 68, 68, 0.15)', border: '1px solid rgba(239, 68, 68, 0.3)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#f87171' }}>
                <ShieldAlert size={18} />
              </div>
              <h3 style={{ color: '#fff', fontSize: '1.05rem', fontWeight: '700', margin: 0 }}>Seller Details &amp; Grievance Officer</h3>
            </div>
            <div style={{ color: '#94a3b8', fontSize: '0.84rem', lineHeight: '1.65', display: 'flex', flexDirection: 'column', gap: '4px', marginBottom: '10px' }}>
              <div><strong style={{ color: '#e2e8f0' }}>Legal Name:</strong> [TODO: Business Legal Name]</div>
              <div><strong style={{ color: '#e2e8f0' }}>Entity Type:</strong> [TODO: Proprietorship / Company / Not yet registered]</div>
              <div><strong style={{ color: '#e2e8f0' }}>Registered Address:</strong> [TODO: Registered Address (India)]</div>
              <div><strong style={{ color: '#e2e8f0' }}>Phone:</strong> [TODO: Phone Number]</div>
              <div><strong style={{ color: '#e2e8f0' }}>GST:</strong> [TODO: GST number or "Not GST registered"]</div>
              <div><strong style={{ color: '#e2e8f0' }}>Grievance Officer:</strong> [TODO: Grievance Officer Name]</div>
            </div>
            <a href="mailto:savezonix@gmail.com?subject=Grievance%20or%20Copyright%20Notice" style={{ color: '#f87171', fontWeight: '700', fontSize: '0.92rem', textDecoration: 'none' }}>
              savezonix@gmail.com
            </a>
          </div>

          <div style={{ background: 'rgba(255, 255, 255, 0.03)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '16px', padding: '20px', display: 'flex', alignItems: 'center', gap: '12px' }}>
            <Clock size={20} color="#34d399" />
            <div style={{ fontSize: '0.85rem', color: '#94a3b8' }}>
              <strong style={{ color: '#f1f5f9' }}>Grievance &amp; Support SLA:</strong> Acknowledged within 48 hours and resolved within 30 days (DPDP Act &amp; Consumer Protection Rules).
            </div>
          </div>
        </div>

        {/* Right Column: Contact Message Form */}
        <div style={{ background: 'linear-gradient(180deg, rgba(15, 23, 42, 0.8) 0%, rgba(10, 15, 29, 0.95) 100%)', border: '1px solid rgba(255, 255, 255, 0.08)', borderRadius: '18px', padding: '30px', backdropFilter: 'blur(16px)' }}>
          <h2 style={{ fontSize: '1.3rem', fontWeight: '800', color: '#fff', marginBottom: '16px', display: 'flex', alignItems: 'center', gap: '10px' }}>
            <MessageSquare size={20} color="#38bdf8" /> Send Us a Message
          </h2>

          {isSubmitted ? (
            <div style={{ background: 'rgba(16, 185, 129, 0.15)', border: '1px solid rgba(16, 185, 129, 0.4)', borderRadius: '12px', padding: '24px', textAlign: 'center', color: '#34d399' }}>
              <CheckCircle2 size={40} style={{ margin: '0 auto 12px' }} />
              <h3 style={{ fontSize: '1.1rem', fontWeight: '700', color: '#fff', marginBottom: '6px' }}>Message Recorded</h3>
              <p style={{ color: '#cbd5e1', fontSize: '0.88rem', margin: '0 0 14px 0' }}>
                {submitResultMsg || `Your message has been submitted for ${formData.email}.`}
              </p>
              <button
                type="button"
                onClick={() => {
                  setIsSubmitted(false);
                  setSubmitResultMsg('');
                  setFormData({ name: '', email: '', subject: 'general', message: '', website: '' });
                }}
                style={{ padding: '8px 16px', background: 'rgba(255,255,255,0.08)', border: '1px solid rgba(255,255,255,0.16)', borderRadius: '8px', color: '#e2e8f0', fontSize: '0.82rem', cursor: 'pointer' }}
              >
                Send Another Message
              </button>
            </div>
          ) : (
            <form onSubmit={handleSubmit} style={{ display: 'flex', flexDirection: 'column', gap: '14px', position: 'relative' }}>
              {/* Hidden Honeypot against automated spam */}
              <input
                type="text"
                name="website"
                value={formData.website}
                onChange={(e) => setFormData({ ...formData, website: e.target.value })}
                tabIndex={-1}
                autoComplete="off"
                aria-hidden="true"
                style={{ position: 'absolute', left: '-9999px', width: '1px', height: '1px', opacity: 0, pointerEvents: 'none' }}
              />

              {submitError && (
                <div style={{ padding: '10px 14px', background: 'rgba(239, 68, 68, 0.15)', border: '1px solid rgba(239, 68, 68, 0.35)', borderRadius: '8px', color: '#fca5a5', fontSize: '0.85rem' }}>
                  {submitError}
                </div>
              )}

              <div>
                <label style={{ display: 'block', fontSize: '0.82rem', fontWeight: '600', color: '#cbd5e1', marginBottom: '6px' }}>Your Name</label>
                <input
                  type="text"
                  required
                  minLength={2}
                  maxLength={120}
                  placeholder="e.g. Rahul Sharma"
                  value={formData.name}
                  onChange={(e) => setFormData({ ...formData, name: e.target.value })}
                  style={{ width: '100%', padding: '10px 14px', background: 'rgba(255, 255, 255, 0.05)', border: '1px solid rgba(255, 255, 255, 0.12)', borderRadius: '8px', color: '#fff', outline: 'none' }}
                />
              </div>

              <div>
                <label style={{ display: 'block', fontSize: '0.82rem', fontWeight: '600', color: '#cbd5e1', marginBottom: '6px' }}>Email Address</label>
                <input
                  type="email"
                  required
                  maxLength={160}
                  placeholder="name@example.com"
                  value={formData.email}
                  onChange={(e) => setFormData({ ...formData, email: e.target.value })}
                  style={{ width: '100%', padding: '10px 14px', background: 'rgba(255, 255, 255, 0.05)', border: '1px solid rgba(255, 255, 255, 0.12)', borderRadius: '8px', color: '#fff', outline: 'none' }}
                />
              </div>

              <div>
                <label style={{ display: 'block', fontSize: '0.82rem', fontWeight: '600', color: '#cbd5e1', marginBottom: '6px' }}>Subject Category</label>
                <select
                  value={formData.subject}
                  onChange={(e) => setFormData({ ...formData, subject: e.target.value })}
                  style={{ width: '100%', padding: '10px 14px', background: '#1e293b', border: '1px solid rgba(255, 255, 255, 0.12)', borderRadius: '8px', color: '#fff', outline: 'none' }}
                >
                  <option value="general">General Inquiry</option>
                  <option value="technical">Technical Support / Bug Report</option>
                  <option value="grievance">DPDP Grievance / Privacy Request</option>
                  <option value="dmca">Copyright / Takedown Compliance</option>
                  <option value="vip">VIP Plans &amp; Billing</option>
                  <option value="partnership">Partnership / Other</option>
                </select>
              </div>

              <div>
                <label style={{ display: 'block', fontSize: '0.82rem', fontWeight: '600', color: '#cbd5e1', marginBottom: '6px' }}>Message</label>
                <textarea
                  rows={4}
                  required
                  minLength={5}
                  maxLength={4000}
                  placeholder="How can we assist you today?"
                  value={formData.message}
                  onChange={(e) => setFormData({ ...formData, message: e.target.value })}
                  style={{ width: '100%', padding: '10px 14px', background: 'rgba(255, 255, 255, 0.05)', border: '1px solid rgba(255, 255, 255, 0.12)', borderRadius: '8px', color: '#fff', outline: 'none', resize: 'vertical' }}
                />
              </div>

              <button
                type="submit"
                disabled={isSubmitting}
                style={{
                  background: 'linear-gradient(135deg, #0284c7 0%, #2563eb 100%)',
                  color: '#fff',
                  border: 'none',
                  padding: '12px 20px',
                  borderRadius: '10px',
                  fontWeight: '700',
                  fontSize: '0.94rem',
                  cursor: isSubmitting ? 'not-allowed' : 'pointer',
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  gap: '8px',
                  boxShadow: '0 4px 18px rgba(37, 99, 235, 0.45)',
                  marginTop: '4px',
                  opacity: isSubmitting ? 0.7 : 1
                }}
              >
                <Send size={16} /> {isSubmitting ? 'Sending...' : 'Submit Message'}
              </button>
            </form>
          )}
        </div>
      </div>
    </div>
  );
}
