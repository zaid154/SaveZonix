const express = require('express');
const mongoose = require('mongoose');
const router = express.Router();
const Feedback = require('../models/Feedback');
const { adminAuth, getClientIp } = require('../middleware/auth');
const { feedbackLimiter } = require('../middleware/rateLimiter');
const { validateBody, feedbackSchema } = require('../middleware/validate');

// POST /api/feedback — Rate-limited & Zod-validated feedback submission
router.post('/', feedbackLimiter, validateBody(feedbackSchema), async (req, res) => {
  try {
    const { source, rating, reasons, comment, message, email } = req.body;
    const combinedComment = (comment || message || '').trim().slice(0, 2000);
    const feedback = new Feedback({
      source: (source || 'web').slice(0, 40),
      rating: Number(rating) || 0,
      reasons: Array.isArray(reasons) ? reasons.map((r) => String(r).slice(0, 120)).slice(0, 20) : [],
      comment: combinedComment,
      email: email ? String(email).trim().slice(0, 160) : '',
      userAgent: String(req.headers['user-agent'] || '').slice(0, 300),
      ip: getClientIp(req)
    });

    await feedback.save();
    return res.status(201).json({
      success: true,
      message: 'Feedback received successfully. Thank you!'
    });
  } catch (err) {
    console.error('[Feedback] Save error:', err);
    return res.status(500).json({
      success: false,
      message: 'Server error saving feedback'
    });
  }
});

// GET /api/feedback — Admin-only view of feedback list
router.get('/', adminAuth, async (req, res) => {
  try {
    const list = await Feedback.find().sort({ createdAt: -1 }).limit(100).lean();
    return res.json({ success: true, count: list.length, feedbacks: list });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to load feedback entries' });
  }
});

// DELETE /api/feedback/:id — Admin-only delete feedback entry
router.delete('/:id', adminAuth, async (req, res) => {
  try {
    const { id } = req.params;
    if (!mongoose.Types.ObjectId.isValid(id)) {
      return res.status(400).json({ success: false, message: 'Invalid feedback ID' });
    }
    const deleted = await Feedback.findByIdAndDelete(id);
    if (!deleted) {
      return res.status(404).json({ success: false, message: 'Feedback entry not found' });
    }
    return res.json({ success: true, message: 'Feedback entry deleted.' });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to delete feedback entry' });
  }
});

module.exports = router;
