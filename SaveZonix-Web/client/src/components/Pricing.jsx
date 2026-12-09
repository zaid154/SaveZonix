import React, { useState, useEffect } from 'react';

export default function Pricing({ appConfig, onSelectVip }) {
  const [paymentMode, setPaymentMode] = useState(appConfig?.paymentMode || 'test');
  const vipPrice = appConfig?.vipMonthlyPriceINR || 99;
  const freeLimit = appConfig?.freeDailyLimit || 3;
  const freeQuality = appConfig?.freeMaxQuality || '720p';

  useEffect(() => {
    fetch('/api/payment/mode')
      .then((res) => (res.ok ? res.json() : null))
      .then((data) => {
        if (data && data.mode) setPaymentMode(data.mode);
      })
      .catch(() => {});
  }, []);

  return (
    <section className="section-container" id="pricing">
      <div className="section-header">
        <span className="section-tag">Pricing</span>
        <h2 className="section-title">Simple, Transparent Plans</h2>
        <p className="section-desc">Free daily quota ({freeLimit}/day up to {freeQuality}), or upgrade for higher caps and 4K access.</p>
      </div>

      {paymentMode !== 'live' && (
        <div style={{
          maxWidth: '720px',
          margin: '0 auto 24px auto',
          padding: '10px 16px',
          borderRadius: '10px',
          background: 'rgba(245, 158, 11, 0.14)',
          border: '1px solid rgba(245, 158, 11, 0.4)',
          color: '#fbbf24',
          fontSize: '13.5px',
          fontWeight: 700,
          textAlign: 'center'
        }}>
          Demo mode: no real money will be charged.
        </div>
      )}

      <div className="pricing-grid">
        {/* Free Plan */}
        <div className="pricing-card">
          <div className="plan-name">Free Plan</div>
          <div className="plan-price">₹0 <span>/ month</span></div>
          <p className="section-desc">For occasional YouTube video and audio downloads.</p>

          <ul className="plan-features">
            <li>✓ {freeLimit} Downloads Daily</li>
            <li>✓ Up to {freeQuality} Video Quality</li>
            <li>✓ Up to 128kbps Audio</li>
            <li>✓ Web Video Preview</li>
            <li>✓ Local Companion Extension</li>
          </ul>

          <a href="/#studio" className="btn-plan secondary">
            Use Web Utility
          </a>
        </div>

        {/* Pro Plan */}
        <div className="pricing-card featured">
          <div className="featured-ribbon">POPULAR</div>
          <div className="plan-name">SaveZonix Pro</div>
          <div className="plan-price">₹{vipPrice} <span>/ month</span></div>
          <p className="section-desc">One-time pass (no auto-renew) for higher quotas and 4K quality.</p>

          <ul className="plan-features">
            <li>✓ <strong>Higher Daily Quotas</strong> (100/day on Pro)</li>
            <li>✓ <strong>Up to 4K</strong> Video Quality</li>
            <li>✓ <strong>High Priority Speeds</strong></li>
            <li>✓ <strong>YouTube Playlist Support</strong></li>
            <li>✓ <strong>Up to 320kbps MP3</strong></li>
            <li>✓ <strong>Email Support</strong></li>
          </ul>

          <button onClick={onSelectVip} className="btn-plan primary">
            View Paid Plans
          </button>
        </div>
      </div>
    </section>
  );
}
