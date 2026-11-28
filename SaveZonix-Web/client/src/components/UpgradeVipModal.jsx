import React, { useState, useEffect } from 'react';

export default function UpgradeVipModal({ isOpen, onClose, onSuccess, user, appConfig }) {
  const [selectedPlan, setSelectedPlan] = useState('monthly');
  const [paymentMode, setPaymentMode] = useState(appConfig?.paymentMode || 'test');

  useEffect(() => {
    if (!isOpen) return;
    fetch('/api/payment/mode')
      .then((res) => (res.ok ? res.json() : null))
      .then((data) => {
        if (data && data.mode) setPaymentMode(data.mode);
      })
      .catch(() => {});
  }, [isOpen]);
  const monthlyPrice = Number(appConfig?.vipMonthlyPriceINR) || 99;
  const annualPrice = Number(appConfig?.vipAnnualPriceINR) || Math.round(monthlyPrice * 12 * 0.8);
  const lifetimePrice = Number(appConfig?.vipLifetimePriceINR) || 1999;
  const selectedPlanPrice = selectedPlan === 'monthly'
    ? monthlyPrice
    : selectedPlan === 'annual'
    ? annualPrice
    : lifetimePrice;
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [successMsg, setSuccessMsg] = useState('');

  // Guest inputs
  const [guestEmail, setGuestEmail] = useState('');
  const [guestName, setGuestName] = useState('');
  const [ageAndTermsAccepted, setAgeAndTermsAccepted] = useState(false);
  const [marketingOptIn, setMarketingOptIn] = useState(false);

  if (!isOpen) return null;

  function loadRazorpayScript() {
    return new Promise((resolve) => {
      if (window.Razorpay) {
        return resolve(true);
      }
      const script = document.createElement('script');
      script.src = 'https://checkout.razorpay.com/v1/checkout.js';
      script.onload = () => resolve(true);
      script.onerror = () => resolve(false);
      document.body.appendChild(script);
    });
  }

  async function handleCheckout() {
    setError('');
    if (!ageAndTermsAccepted) {
      setError('Before checkout, please confirm that you are 18+ and agree to the Terms & Privacy Policy.');
      return;
    }
    setLoading(true);

    try {
      const email = user?.email || guestEmail.trim();
      const name = user?.name || guestName.trim() || 'Customer';

      if (!email) {
        setError('Please enter a valid email address to associate with your subscription.');
        setLoading(false);
        return;
      }

      const scriptLoaded = await loadRazorpayScript();
      if (!scriptLoaded) {
        throw new Error('Unable to load payment gateway. Check your internet connection.');
      }

      const token = localStorage.getItem('savezonix_token') || localStorage.getItem('savezonix_cloud_token') || '';
      const orderRes = await fetch('/api/payment/create-order', {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          ...(token ? { 'Authorization': `Bearer ${token}` } : {})
        },
        body: JSON.stringify({
          plan: selectedPlan,
          email,
          name,
          ageAndTermsAccepted: true,
          marketingOptIn: Boolean(marketingOptIn)
        })
      });

      const orderData = await orderRes.json();
      if (!orderRes.ok) {
        throw new Error(orderData.error || 'Failed to create payment order');
      }

      const options = {
        key: orderData.keyId,
        amount: orderData.amount * 100,
        currency: orderData.currency || 'INR',
        name: 'SaveZonix',
        description: `${selectedPlan.toUpperCase()} VIP Subscription`,
        order_id: orderData.orderId,
        prefill: {
          name,
          email
        },
        theme: {
          color: '#2563eb'
        },
        handler: async function (response) {
          try {
            setLoading(true);
            const verifyRes = await fetch('/api/payment/verify', {
              method: 'POST',
              credentials: 'include',
              headers: {
                'Content-Type': 'application/json',
                ...(token ? { 'Authorization': `Bearer ${token}` } : {})
              },
              body: JSON.stringify({
                razorpay_order_id: response.razorpay_order_id,
                razorpay_payment_id: response.razorpay_payment_id,
                razorpay_signature: response.razorpay_signature,
                plan: selectedPlan,
                userId: orderData.user?.id,
                userEmail: email,
                method: 'Razorpay UPI / Online'
              })
            });

            const verifyData = await verifyRes.json();
            if (!verifyRes.ok) {
              throw new Error(verifyData.error || 'Payment verification failed');
            }

            if (verifyData.token) {
              localStorage.setItem('savezonix_token', verifyData.token);
              localStorage.setItem('savezonix_cloud_token', verifyData.token);
            }
            if (verifyData.user) {
              localStorage.setItem('savezonix_user', JSON.stringify(verifyData.user));
              localStorage.setItem('savezonix_cloud_user', JSON.stringify(verifyData.user));
            }

            setSuccessMsg(`Your ${selectedPlan} VIP subscription is now active! All restrictions have been unlocked.`);
            if (onSuccess) onSuccess(verifyData.user);
          } catch (err) {
            setError(err.message);
          } finally {
            setLoading(false);
          }
        },
        modal: {
          ondismiss: function () {
            setLoading(false);
          }
        }
      };

      const paymentObject = new window.Razorpay(options);
      paymentObject.open();
    } catch (err) {
      setError(err.message);
      setLoading(false);
    }
  }

  return (
    <div
      style={{
        position: 'fixed',
        inset: 0,
        backgroundColor: 'rgba(3, 7, 18, 0.85)',
        backdropFilter: 'blur(10px)',
        zIndex: 99999,
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        padding: '20px'
      }}
    >
      <div
        className="sz-modal-box sz-vip-modal-box"
        style={{
          width: '100%',
          maxWidth: '560px',
          background: '#0d131f',
          border: '1px solid #1e293b',
          boxShadow: '0 25px 50px rgba(0, 0, 0, 0.7)',
          position: 'relative',
          maxHeight: '90dvh',
          overflowY: 'auto'
        }}
      >
        {/* Close Button */}
        <button
          onClick={onClose}
          aria-label="Close modal"
          style={{
            position: 'absolute',
            top: '12px',
            right: '12px',
            background: 'transparent',
            border: 'none',
            color: '#64748b',
            fontSize: '18px',
            cursor: 'pointer',
            minWidth: '44px',
            minHeight: '44px',
            display: 'inline-flex',
            alignItems: 'center',
            justifyContent: 'center',
            padding: '8px'
          }}
        >
          ✕
        </button>

        {successMsg ? (
          <div style={{ textAlign: 'center', padding: '24px 0' }}>
            <div
              style={{
                width: '56px',
                height: '56px',
                margin: '0 auto 16px',
                borderRadius: '50%',
                background: 'rgba(16, 185, 129, 0.15)',
                border: '1px solid #10b981',
                color: '#10b981',
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                fontSize: '24px',
                fontWeight: 700
              }}
            >
              ✓
            </div>
            <h3 style={{ fontSize: '18px', fontWeight: 700, color: '#f8fafc', margin: '0 0 8px 0' }}>
              Subscription Verified
            </h3>
            <p style={{ color: '#94a3b8', fontSize: '13px', lineHeight: 1.5, margin: '0 0 20px 0' }}>
              {successMsg}
            </p>
            <button
              onClick={onClose}
              style={{
                padding: '10px 24px',
                background: '#2563eb',
                border: 'none',
                borderRadius: '8px',
                color: '#ffffff',
                fontSize: '13px',
                fontWeight: 600,
                cursor: 'pointer'
              }}
            >
              Continue to Application
            </button>
          </div>
        ) : (
          <>
            <div style={{ textAlign: 'center', marginBottom: '22px' }}>
              <span
                style={{
                  display: 'inline-block',
                  padding: '4px 12px',
                  background: 'rgba(245, 158, 11, 0.15)',
                  border: '1px solid rgba(245, 158, 11, 0.3)',
                  borderRadius: '16px',
                  color: '#fbbf24',
                  fontSize: '11px',
                  fontWeight: 700,
                  letterSpacing: '0.6px',
                  textTransform: 'uppercase',
                  marginBottom: '10px'
                }}
              >
                VIP Pro
              </span>
              <h2 style={{ fontSize: '20px', fontWeight: 700, color: '#f8fafc', margin: '0 0 6px 0' }}>
                Upgrade SaveZonix Plan
              </h2>
              <p style={{ color: '#94a3b8', fontSize: '13px', margin: 0 }}>
                Higher daily download quotas, up to 4K YouTube resolution, and playlist support.
              </p>
              {paymentMode !== 'live' && (
                <div style={{
                  marginTop: '12px',
                  padding: '8px 12px',
                  background: 'rgba(245, 158, 11, 0.14)',
                  border: '1px solid rgba(245, 158, 11, 0.4)',
                  borderRadius: '8px',
                  color: '#fbbf24',
                  fontSize: '12.5px',
                  fontWeight: 700
                }}>
                  Demo mode: no real money will be charged.
                </div>
              )}
            </div>

            {error && (
              <div style={{ padding: '10px 14px', background: 'rgba(239, 68, 68, 0.15)', border: '1px solid #ef4444', borderRadius: '8px', color: '#f87171', fontSize: '12px', marginBottom: '16px' }}>
                {error}
              </div>
            )}

            {/* Plan Selector Grid */}
            <div className="vip-plans-grid" style={{ marginBottom: '18px' }}>
              {/* Monthly */}
              <div
                onClick={() => setSelectedPlan('monthly')}
                style={{
                  padding: '14px 10px',
                  background: selectedPlan === 'monthly' ? '#131f37' : '#060a12',
                  border: `1.5px solid ${selectedPlan === 'monthly' ? '#2563eb' : '#1e293b'}`,
                  borderRadius: '10px',
                  textAlign: 'center',
                  cursor: 'pointer',
                  transition: '0.15s'
                }}
              >
                <div style={{ fontSize: '11.5px', color: '#94a3b8', fontWeight: 600 }}>Monthly</div>
                <div style={{ fontSize: '18px', fontWeight: 800, color: '#f8fafc', margin: '4px 0 2px 0' }}>
                  ₹{monthlyPrice}
                </div>
                <div style={{ fontSize: '10.5px', color: '#64748b' }}>30 Days</div>
              </div>

              {/* Annual */}
              <div
                onClick={() => setSelectedPlan('annual')}
                style={{
                  padding: '14px 10px',
                  background: selectedPlan === 'annual' ? '#131f37' : '#060a12',
                  border: `1.5px solid ${selectedPlan === 'annual' ? '#2563eb' : '#1e293b'}`,
                  borderRadius: '10px',
                  textAlign: 'center',
                  cursor: 'pointer',
                  position: 'relative',
                  transition: '0.15s'
                }}
              >
                <div
                  style={{
                    position: 'absolute',
                    top: '-9px',
                    left: '50%',
                    transform: 'translateX(-50%)',
                    background: '#2563eb',
                    color: '#ffffff',
                    fontSize: '9px',
                    fontWeight: 700,
                    padding: '2px 6px',
                    borderRadius: '8px',
                    whiteSpace: 'nowrap'
                  }}
                >
                  Best Value
                </div>
                <div style={{ fontSize: '11.5px', color: '#94a3b8', fontWeight: 600 }}>Annual</div>
                <div style={{ fontSize: '18px', fontWeight: 800, color: '#f8fafc', margin: '4px 0 2px 0' }}>
                  ₹{annualPrice}
                </div>
                <div style={{ fontSize: '10.5px', color: '#38bdf8' }}>Save ₹{Math.max(0, (monthlyPrice * 12) - annualPrice)}</div>
              </div>

              {/* Lifetime */}
              <div
                onClick={() => setSelectedPlan('lifetime')}
                style={{
                  padding: '14px 10px',
                  background: selectedPlan === 'lifetime' ? '#131f37' : '#060a12',
                  border: `1.5px solid ${selectedPlan === 'lifetime' ? '#2563eb' : '#1e293b'}`,
                  borderRadius: '10px',
                  textAlign: 'center',
                  cursor: 'pointer',
                  position: 'relative',
                  transition: '0.15s'
                }}
              >
                <div
                  style={{
                    position: 'absolute',
                    top: '-9px',
                    left: '50%',
                    transform: 'translateX(-50%)',
                    background: '#f59e0b',
                    color: '#000000',
                    fontSize: '9px',
                    fontWeight: 700,
                    padding: '2px 6px',
                    borderRadius: '8px',
                    whiteSpace: 'nowrap'
                  }}
                >
                  Founder Pass
                </div>
                <div style={{ fontSize: '11.5px', color: '#94a3b8', fontWeight: 600 }}>Lifetime</div>
                <div style={{ fontSize: '18px', fontWeight: 800, color: '#f8fafc', margin: '4px 0 2px 0' }}>
                  ₹{lifetimePrice}
                </div>
                <div style={{ fontSize: '10.5px', color: '#fbbf24' }}>One-Time</div>
              </div>
            </div>

            {/* Feature Checklist */}
            <div style={{ background: '#060a12', border: '1px solid #1a2333', borderRadius: '10px', padding: '14px', marginBottom: '18px' }}>
              <div className="vip-checklist-grid">
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <span style={{ color: '#10b981', fontWeight: 700 }}>✓</span>
                  <span>Higher daily quota (fair-use limits apply)</span>
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <span style={{ color: '#10b981', fontWeight: 700 }}>✓</span>
                  <span>Up to 4K YouTube video quality</span>
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <span style={{ color: '#10b981', fontWeight: 700 }}>✓</span>
                  <span>Priority stream resolution</span>
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <span style={{ color: '#10b981', fontWeight: 700 }}>✓</span>
                  <span>Up to 320kbps MP3 &amp; YouTube playlists</span>
                </div>
              </div>
            </div>

            {/* User Details Input if Guest */}
            {!user && (
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: '10px', marginBottom: '16px' }}>
                <div>
                  <label style={{ display: 'block', fontSize: '11.5px', color: '#94a3b8', marginBottom: '4px' }}>
                    Email Address
                  </label>
                  <input
                    type="email"
                    value={guestEmail}
                    onChange={(e) => setGuestEmail(e.target.value)}
                    placeholder="user@example.com"
                    style={{ width: '100%', padding: '8px 10px', background: '#060a12', border: '1px solid #1e293b', borderRadius: '6px', color: '#f8fafc', fontSize: '12px' }}
                  />
                </div>
                <div>
                  <label style={{ display: 'block', fontSize: '11.5px', color: '#94a3b8', marginBottom: '4px' }}>
                    Full Name (Optional)
                  </label>
                  <input
                    type="text"
                    value={guestName}
                    onChange={(e) => setGuestName(e.target.value)}
                    placeholder="Your Name"
                    style={{ width: '100%', padding: '8px 10px', background: '#060a12', border: '1px solid #1e293b', borderRadius: '6px', color: '#f8fafc', fontSize: '12px' }}
                  />
                </div>
              </div>
            )}

            {/* Consent & Age Checkboxes (DPDP compliance - unchecked by default) */}
            <div style={{ display: 'flex', flexDirection: 'column', gap: '8px', marginBottom: '12px' }}>
              <label style={{ display: 'flex', alignItems: 'flex-start', gap: '8px', fontSize: '12px', color: '#e2e8f0', cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={ageAndTermsAccepted}
                  onChange={(e) => setAgeAndTermsAccepted(e.target.checked)}
                  style={{ marginTop: '2px', accentColor: '#2563eb' }}
                />
                <span>I confirm I am 18+ and agree to the Terms / Refund / Privacy Policy (required).</span>
              </label>
              <label style={{ display: 'flex', alignItems: 'flex-start', gap: '8px', fontSize: '12px', color: '#94a3b8', cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={marketingOptIn}
                  onChange={(e) => setMarketingOptIn(e.target.checked)}
                  style={{ marginTop: '2px', accentColor: '#2563eb' }}
                />
                <span>I want to receive product updates and offer alerts via email (optional).</span>
              </label>
            </div>

            {/* Action Button */}
            <button
              onClick={handleCheckout}
              disabled={loading}
              style={{
                width: '100%',
                padding: '12px',
                background: '#2563eb',
                border: 'none',
                borderRadius: '8px',
                color: '#ffffff',
                fontSize: '14px',
                fontWeight: 700,
                cursor: 'pointer',
                marginBottom: '6px'
              }}
            >
              {loading ? 'Processing...' : `Pay via UPI / Card (₹${selectedPlanPrice.toLocaleString('en-IN')})`}
            </button>
          </>
        )}
      </div>
    </div>
  );
}
