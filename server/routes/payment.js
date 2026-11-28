const express = require('express');
const crypto = require('crypto');
const mongoose = require('mongoose');
const AppConfig = require('../models/AppConfig');
const Payment = require('../models/Payment');
const User = require('../models/User');
const Plan = require('../models/Plan');
const Coupon = require('../models/Coupon');
const { activateSubscription } = require('../services/subscriptionService');
const {
  authenticateToken,
  optionalAuth,
  isUserActive,
  signUserToken,
  setAuthCookie
} = require('../middleware/auth');
const { paymentLimiter } = require('../middleware/rateLimiter');
const {
  validateBody,
  applyCouponSchema,
  createOrderSchema,
  verifyPaymentSchema
} = require('../middleware/validate');
const {
  timingSafeEqualStr,
  isPrivateMode,
  isLivePaymentsAllowed,
  getPaymentMode,
  CURRENT_POLICY_VERSION
} = require('../config/env');
const { publicCache, adminCache } = require('../utils/cache');

const router = express.Router();

// Phase 3.2: Block all payment routes while site runs in PRIVATE_MODE=true
router.use((req, res, next) => {
  if (isPrivateMode()) {
    return res.status(503).json({
      success: false,
      code: 'PAYMENTS_DISABLED_PRIVATE_MODE',
      error: 'Payments are disabled while this project is in private mode.'
    });
  }
  return next();
});

// GET /api/payment/mode — Expose active payment mode ("test" | "live")
router.get('/mode', async (req, res) => {
  try {
    const { keyId } = await getRazorpayKeys();
    const mode = getPaymentMode(keyId);
    return res.json({ success: true, mode });
  } catch {
    return res.json({ success: true, mode: getPaymentMode() });
  }
});

async function getRazorpayKeys() {
  const config = await AppConfig.findOne().lean();
  const keyId = (config && config.razorpayKeyId && config.razorpayKeyId.trim()) || process.env.RAZORPAY_KEY_ID || '';
  const keySecret = (config && config.razorpayKeySecret && config.razorpayKeySecret.trim()) || process.env.RAZORPAY_KEY_SECRET || '';
  return { keyId, keySecret, config };
}

async function resolvePlanFromDb(planIdOrSlug, billingCycleInput) {
  let plan = null;
  const normalizedInput = String(planIdOrSlug || '').trim();

  if (normalizedInput) {
    if (mongoose.Types.ObjectId.isValid(normalizedInput)) {
      plan = await publicCache.getOrLoad(
        `plan:id:${normalizedInput}`,
        () => Plan.findById(normalizedInput).lean(),
        { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
      );
    }
    if (!plan && !['monthly', 'annual', 'yearly', 'lifetime'].includes(normalizedInput.toLowerCase())) {
      const slug = normalizedInput.toLowerCase();
      plan = await publicCache.getOrLoad(
        `plan:slug:${slug}`,
        () => Plan.findOne({ slug }).lean(),
        { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
      );
    }
  }

  if (!plan) {
    plan = await publicCache.getOrLoad(
      'plan:slug:pro',
      () => Plan.findOne({ slug: 'pro' }).lean(),
      { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
    );
  }
  return plan;
}

function computeServerPrice({ plan, config, billingCycle }) {
  const cycle = String(billingCycle || plan?.billingPeriod || 'monthly').toLowerCase();
  if (cycle === 'lifetime') {
    const lifetimePrice = Number(config?.vipLifetimePriceINR) || (Number(plan?.priceINR || 99) * 20);
    return { basePrice: lifetimePrice, billingPeriod: 'lifetime' };
  }
  if (cycle === 'yearly' || cycle === 'annual') {
    const yearlyPrice = Math.round(Number(plan?.priceINR || config?.vipMonthlyPriceINR || 99) * 12 * 0.8);
    return { basePrice: yearlyPrice, billingPeriod: 'yearly' };
  }
  return { basePrice: Number(plan?.priceINR || config?.vipMonthlyPriceINR || 99), billingPeriod: 'monthly' };
}

// ─────────────────────────────────────────────────────────────
// 1. Validate & Preview Coupon Code
// ─────────────────────────────────────────────────────────────
router.post('/apply-coupon', paymentLimiter, optionalAuth, validateBody(applyCouponSchema), async (req, res) => {
  try {
    const rawCode = (req.body.code || req.body.couponCode || '').toUpperCase().trim();
    const { planId, billingCycle } = req.body;

    const coupon = await Coupon.findOne({ code: rawCode, isActive: true }).lean();
    if (!coupon) {
      return res.status(404).json({ success: false, message: 'Invalid or inactive coupon code' });
    }

    if (coupon.expiresAt && new Date(coupon.expiresAt) < new Date()) {
      return res.status(400).json({ success: false, message: 'This coupon code has expired' });
    }

    if (coupon.usedCount >= coupon.maxUses) {
      return res.status(400).json({ success: false, message: 'This coupon code usage limit has been reached' });
    }

    if (req.user && Array.isArray(coupon.redeemedBy) && coupon.redeemedBy.some((id) => String(id) === String(req.user.userId))) {
      return res.status(400).json({ success: false, message: 'You have already used this coupon code.' });
    }

    const config = await AppConfig.findOne().lean();
    const plan = planId ? await resolvePlanFromDb(planId, billingCycle) : null;
    const { basePrice: originalPrice } = computeServerPrice({ plan, config, billingCycle });

    let discountAmount = 0;
    if (coupon.discountType === 'percentage') {
      discountAmount = (originalPrice * coupon.discountValue) / 100;
    } else {
      discountAmount = Math.min(originalPrice, coupon.discountValue);
    }

    const finalPrice = Math.max(0, Math.round((originalPrice - discountAmount) * 100) / 100);

    return res.json({
      success: true,
      code: coupon.code,
      discountType: coupon.discountType,
      discountValue: coupon.discountValue,
      originalPrice,
      discountAmount: Math.round(discountAmount * 100) / 100,
      finalPrice
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to validate coupon code' });
  }
});

// ─────────────────────────────────────────────────────────────
// 2. Create Razorpay Order from Dynamic DB Plan (Atomic Coupon Claim)
// ─────────────────────────────────────────────────────────────
router.post('/create-order', paymentLimiter, optionalAuth, validateBody(createOrderSchema), async (req, res) => {
  let claimedCouponId = null;
  let claimedUserId = null;

  try {
    const { planId, plan: legacyPlanName, email, name, couponCode, billingCycle, ageAndTermsAccepted, marketingOptIn } = req.body;
    if (ageAndTermsAccepted !== true) {
      return res.status(400).json({ error: 'You must confirm 18+ age eligibility and accept the Terms & Privacy Policy before checkout.' });
    }
    const { keyId, keySecret, config } = await getRazorpayKeys();

    if (!keyId || !keySecret) {
      return res.status(503).json({
        error: 'Razorpay gateway is not configured yet. Configure Key ID and Secret in Admin Settings.'
      });
    }

    const paymentMode = getPaymentMode(keyId);
    if (paymentMode === 'live' && !isLivePaymentsAllowed()) {
      return res.status(503).json({
        error: 'Live payments are locked until ALLOW_LIVE_PAYMENTS="true" is explicitly enabled.'
      });
    }

    const effectiveCycle = billingCycle
      || (['monthly', 'annual', 'yearly', 'lifetime'].includes(String(legacyPlanName || '').toLowerCase())
          ? String(legacyPlanName).toLowerCase()
          : 'monthly');

    const plan = await resolvePlanFromDb(planId || legacyPlanName, effectiveCycle);
    if (!plan || !plan._id) {
      return res.status(404).json({ error: 'Selected subscription plan not found.' });
    }

    if (Number(plan.priceINR) <= 0) {
      return res.status(400).json({ error: 'Free plans do not require payment.' });
    }

    // Resolve authenticated user safely without allowing guest spoofing of existing password-protected accounts
    let user = null;
    if (req.user && req.user.userId) {
      user = await User.findById(req.user.userId);
      if (!user || !isUserActive(user)) {
        return res.status(403).json({ error: 'Account unavailable for billing.' });
      }
    } else if (email) {
      const normalizedEmail = email.toLowerCase().trim();
      const existing = await User.findOne({
        $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
      });
      if (existing) {
        if (existing.password || existing.PasswordHash || String(existing.role || '').toLowerCase() === 'admin') {
          return res.status(401).json({ error: 'An account with this email already exists. Please sign in first to upgrade.' });
        }
        if (!isUserActive(existing)) {
          return res.status(403).json({ error: 'Account is suspended or banned.' });
        }
        user = existing;
      } else {
        const freePlan = await Plan.findOne({ slug: 'free' }).lean();
        user = await User.create({
          name: (name || normalizedEmail.split('@')[0]).slice(0, 60),
          email: normalizedEmail,
          role: 'free',
          planId: freePlan ? freePlan._id : null,
          planSlug: 'free',
          isActive: true,
          isVip: false,
          tokenVersion: 0
        });
      }
    }

    if (!user) {
      return res.status(401).json({ error: 'Please sign in before creating a payment order.' });
    }

    // Record DPDP consent & age confirmation timestamp on account
    user.consentAccepted = true;
    user.isAdultDeclared = true;
    user.consentAcceptedAt = new Date();
    user.consentPolicyVersion = CURRENT_POLICY_VERSION;
    if (typeof marketingOptIn === 'boolean') {
      user.marketingOptIn = marketingOptIn;
      user.marketingOptInAt = marketingOptIn ? new Date() : user.marketingOptInAt;
    }
    await user.save().catch(() => {});

    const { basePrice, billingPeriod } = computeServerPrice({ plan, config, billingCycle: effectiveCycle });
    let finalPriceINR = basePrice;

    // Atomic singleflight DB coupon reservation (prevents parallel coupon reuse / maxUses race condition)
    let appliedCoupon = null;
    if (couponCode) {
      const normalizedCode = String(couponCode).toUpperCase().trim();
      const now = new Date();
      const claimed = await Coupon.findOneAndUpdate(
        {
          code: normalizedCode,
          isActive: true,
          $expr: { $lt: ['$usedCount', '$maxUses'] },
          redeemedBy: { $ne: user._id },
          $or: [{ expiresAt: null }, { expiresAt: { $gt: now } }]
        },
        {
          $inc: { usedCount: 1 },
          $addToSet: { redeemedBy: user._id }
        },
        { new: true }
      );

      if (!claimed) {
        return res.status(400).json({ error: 'Coupon code is invalid, expired, exhausted, or already redeemed on your account.' });
      }

      appliedCoupon = claimed;
      claimedCouponId = claimed._id;
      claimedUserId = user._id;

      const discount = claimed.discountType === 'percentage'
        ? (finalPriceINR * claimed.discountValue) / 100
        : claimed.discountValue;
      finalPriceINR = Math.max(1, Math.round((finalPriceINR - discount) * 100) / 100);
    }

    const authHeader = 'Basic ' + Buffer.from(`${keyId}:${keySecret}`).toString('base64');
    const orderPayload = {
      amount: Math.round(finalPriceINR * 100),
      currency: 'INR',
      receipt: `sz_${Date.now()}_${user._id.toString().slice(-4)}`,
      notes: {
        userId: user._id.toString(),
        userEmail: user.email,
        planId: plan._id.toString(),
        planSlug: plan.slug,
        billingPeriod,
        couponCode: appliedCoupon ? appliedCoupon.code : ''
      }
    };

    const rzpResponse = await fetch('https://api.razorpay.com/v1/orders', {
      method: 'POST',
      headers: {
        'Authorization': authHeader,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify(orderPayload),
      signal: AbortSignal.timeout(15000)
    });

    const rzpOrder = await rzpResponse.json().catch(() => ({}));
    if (!rzpResponse.ok || !rzpOrder.id) {
      if (claimedCouponId && claimedUserId) {
        await Coupon.findByIdAndUpdate(claimedCouponId, {
          $inc: { usedCount: -1 },
          $pull: { redeemedBy: claimedUserId }
        }).catch(() => {});
      }
      return res.status(502).json({
        error: rzpOrder.error?.description || 'Failed to create Razorpay order'
      });
    }

    await Payment.create({
      userId: user._id,
      userEmail: user.email,
      userName: user.name || 'Customer',
      planId: plan._id,
      orderId: rzpOrder.id,
      amount: finalPriceINR,
      currency: 'INR',
      plan: plan.slug,
      billingPeriod,
      couponCode: appliedCoupon ? appliedCoupon.code : null,
      mode: paymentMode,
      status: 'pending'
    });

    return res.json({
      success: true,
      mode: paymentMode,
      orderId: rzpOrder.id,
      amount: finalPriceINR,
      currency: 'INR',
      keyId,
      plan: {
        id: plan._id,
        name: plan.name,
        slug: plan.slug,
        billingPeriod,
        priceINR: finalPriceINR
      },
      user: {
        id: user._id,
        name: user.name,
        email: user.email
      }
    });
  } catch (err) {
    if (claimedCouponId && claimedUserId) {
      await Coupon.findByIdAndUpdate(claimedCouponId, {
        $inc: { usedCount: -1 },
        $pull: { redeemedBy: claimedUserId }
      }).catch(() => {});
    }
    console.error('[Payment] create-order error:', err);
    return res.status(500).json({ error: 'Payment initialization failed' });
  }
});

// ─────────────────────────────────────────────────────────────
// 3. Verify Payment & Activate Plan (Idempotent, DB-Authoritative, Timing-Safe)
// ─────────────────────────────────────────────────────────────
router.post('/verify', paymentLimiter, optionalAuth, validateBody(verifyPaymentSchema), async (req, res) => {
  try {
    const {
      razorpay_order_id,
      razorpay_payment_id,
      razorpay_signature,
      method = 'UPI / Cards'
    } = req.body;

    const { keySecret } = await getRazorpayKeys();
    if (!keySecret) {
      return res.status(503).json({ error: 'Razorpay secret key is not configured.' });
    }

    const existingPayment = await Payment.findOne({ orderId: razorpay_order_id });
    if (!existingPayment) {
      return res.status(404).json({ error: 'Order record not found.' });
    }

    // If caller is authenticated, verify they own this order
    if (req.user && String(existingPayment.userId) !== String(req.user.userId) && req.user.role !== 'admin') {
      return res.status(403).json({ error: 'Forbidden: Order belongs to a different account.' });
    }

    const textToSign = `${razorpay_order_id}|${razorpay_payment_id}`;
    const expectedSignature = crypto
      .createHmac('sha256', keySecret)
      .update(textToSign)
      .digest('hex');

    if (!timingSafeEqualStr(expectedSignature, razorpay_signature.toLowerCase())) {
      if (existingPayment.status === 'pending') {
        await Payment.findOneAndUpdate(
          { _id: existingPayment._id, status: 'pending' },
          { status: 'failed', updatedAt: new Date() }
        );
      }
      return res.status(400).json({ error: 'Invalid payment signature. Verification failed.' });
    }

    const user = await User.findById(existingPayment.userId);
    if (!user || !isUserActive(user)) {
      return res.status(403).json({ error: 'User account unavailable.' });
    }

    // Prevent unauthenticated session hijacking for existing password-protected / admin accounts
    if (!req.user && (user.password || user.PasswordHash || String(user.role || '').toLowerCase() === 'admin')) {
      return res.status(401).json({ error: 'Please sign in to complete verification for your account.' });
    }

    // Derive plan strictly from DB Payment record (never client req.body)
    let plan = existingPayment.planId ? await Plan.findById(existingPayment.planId) : null;
    if (!plan && existingPayment.plan) {
      plan = await Plan.findOne({ slug: String(existingPayment.plan).toLowerCase() });
    }
    if (!plan) {
      plan = await Plan.findOne({ slug: 'pro' });
    }
    if (!plan) {
      return res.status(500).json({ error: 'Associated subscription plan record missing.' });
    }

    // Atomic compare-and-set prevents duplicate replay extensions of VIP duration
    const updatedPayment = await Payment.findOneAndUpdate(
      { _id: existingPayment._id, status: { $ne: 'completed' } },
      {
        $set: {
          paymentId: razorpay_payment_id,
          razorpaySignature: razorpay_signature,
          status: 'completed',
          paymentMethod: String(method).slice(0, 60),
          updatedAt: new Date()
        }
      },
      { new: true }
    );

    let expiryDate = user.vipExpiresAt;
    if (updatedPayment) {
      const activation = await activateSubscription(
        user._id,
        plan._id,
        existingPayment.billingPeriod || plan.billingPeriod || 'monthly'
      );
      expiryDate = activation.expiryDate;
      adminCache.invalidatePrefix('admin:');
    }

    const refreshedUser = await User.findById(user._id);
    const token = signUserToken(refreshedUser, '7d');
    setAuthCookie(res, token);

    return res.json({
      success: true,
      alreadyVerified: !updatedPayment,
      token,
      user: {
        id: refreshedUser._id,
        name: refreshedUser.name,
        email: refreshedUser.email,
        role: refreshedUser.role,
        isVip: refreshedUser.isVip,
        plan: {
          id: plan._id,
          name: plan.name,
          slug: plan.slug,
          maxVideoQuality: plan.maxVideoQuality
        },
        vipExpiresAt: expiryDate
      },
      payment: {
        orderId: razorpay_order_id,
        paymentId: razorpay_payment_id,
        amount: existingPayment.amount
      }
    });
  } catch (err) {
    console.error('[Payment] verify error:', err);
    return res.status(500).json({ error: 'Payment verification failed' });
  }
});

// ─────────────────────────────────────────────────────────────
// 4. Webhook Listener (Mandatory Raw-Body HMAC Signature Verification)
// ─────────────────────────────────────────────────────────────
router.post('/webhook', async (req, res) => {
  try {
    const { keySecret } = await getRazorpayKeys();
    const webhookSecret = (process.env.RAZORPAY_WEBHOOK_SECRET || keySecret || '').trim();
    const webhookSignature = typeof req.headers['x-razorpay-signature'] === 'string'
      ? req.headers['x-razorpay-signature'].trim()
      : '';

    if (!webhookSecret || !webhookSignature) {
      return res.status(401).json({ error: 'Missing required webhook verification signature.' });
    }

    const rawPayload = Buffer.isBuffer(req.rawBody)
      ? req.rawBody
      : Buffer.from(JSON.stringify(req.body || {}));

    const expectedDigest = crypto
      .createHmac('sha256', webhookSecret)
      .update(rawPayload)
      .digest('hex');

    if (!timingSafeEqualStr(expectedDigest, webhookSignature.toLowerCase())) {
      return res.status(400).json({ error: 'Invalid webhook signature' });
    }

    const event = req.body?.event;
    console.log(`[Payment Webhook] Verified event: ${event}`);

    if (event === 'payment.captured' || event === 'order.paid') {
      const paymentEntity = req.body.payload?.payment?.entity;
      const orderId = paymentEntity?.order_id;
      const paymentId = paymentEntity?.id;

      if (orderId) {
        const payment = await Payment.findOneAndUpdate(
          { orderId, status: { $ne: 'completed' } },
          {
            $set: {
              status: 'completed',
              paymentId: paymentId || undefined,
              updatedAt: new Date()
            }
          },
          { new: true }
        );

        if (payment && payment.userId && payment.planId) {
          const plan = await Plan.findById(payment.planId);
          if (plan) {
            await activateSubscription(
              payment.userId,
              plan._id,
              payment.billingPeriod || plan.billingPeriod || 'monthly'
            );
            adminCache.invalidatePrefix('admin:');
            console.log(`[Payment Webhook] Activated subscription for ${payment.userEmail} on ${plan.name}`);
          }
        }
      }
    }

    return res.json({ status: 'ok' });
  } catch (err) {
    console.error('[Payment Webhook] Error:', err);
    return res.status(500).json({ error: 'Webhook processing failed' });
  }
});

// ─────────────────────────────────────────────────────────────
// 5. Invoices / Payment History for User Dashboard
// ─────────────────────────────────────────────────────────────
router.get('/invoices', authenticateToken, async (req, res) => {
  try {
    const payments = await Payment.find({ userId: req.user.userId, status: 'completed' })
      .sort({ createdAt: -1 })
      .limit(20)
      .lean();

    return res.json({
      success: true,
      invoices: payments
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to retrieve invoices' });
  }
});

module.exports = router;
