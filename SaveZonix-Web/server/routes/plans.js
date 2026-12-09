const express = require('express');
const mongoose = require('mongoose');
const router = express.Router();
const Plan = require('../models/Plan');
const { publicCache } = require('../utils/cache');

router.get('/', async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      return res.json({ success: true, count: 0, plans: [], offlineFallback: true });
    }
    const plans = await publicCache.getOrLoad(
      'plans:active',
      async () => Plan.find({ isActive: true }).sort({ sortOrder: 1, priceINR: 1 }).lean(),
      { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000 }
    );
    return res.json({
      success: true,
      count: plans.length,
      plans
    });
  } catch (err) {
    console.error('[PlansRoute] Error fetching plans:', err);
    return res.status(500).json({ success: false, message: 'Failed to retrieve plans' });
  }
});

/**
 * GET /api/plans/:identifier (slug or ID)
 */
router.get('/:identifier', async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      return res.status(503).json({ success: false, message: 'Database unavailable' });
    }
    const rawIdentifier = String(req.params.identifier || '').trim();
    if (!/^[a-zA-Z0-9_-]{1,64}$/.test(rawIdentifier)) {
      return res.status(400).json({ success: false, message: 'Invalid plan identifier' });
    }

    const isObjectId = /^[0-9a-fA-F]{24}$/.test(rawIdentifier);
    const cacheKey = isObjectId ? `plan:id:${rawIdentifier}` : `plan:slug:${rawIdentifier.toLowerCase()}`;

    const plan = await publicCache.getOrLoad(
      cacheKey,
      async () => {
        if (isObjectId) {
          const byId = await Plan.findById(rawIdentifier).lean();
          if (byId) return byId;
        }
        return Plan.findOne({ slug: rawIdentifier.toLowerCase() }).lean();
      },
      { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
    );

    if (!plan) {
      return res.status(404).json({ success: false, message: 'Plan not found' });
    }

    return res.json({ success: true, plan });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to retrieve plan' });
  }
});

module.exports = router;
