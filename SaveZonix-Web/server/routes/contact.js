const express = require('express');
const mongoose = require('mongoose');
const router = express.Router();
const ContactMessage = require('../models/ContactMessage');
const { adminAuth, getClientIp } = require('../middleware/auth');
const { feedbackLimiter } = require('../middleware/rateLimiter');
const { validateBody, contactSchema } = require('../middleware/validate');
const { sendContactNotificationEmail } = require('../services/emailService');
const { hashIpAddress } = require('../utils/sanitize');

// POST /api/contact — Rate-limited, Zod-validated contact form with honeypot & DB persistence
router.post('/', feedbackLimiter, validateBody(contactSchema), async (req, res) => {
  try {
    const { name, email, subject, message, website } = req.body;

    // Honeypot check: bots filling hidden "website" field are silently dropped without DB/email work
    if (website && website.trim().length > 0) {
      return res.status(200).json({
        success: true,
        message: 'Message received.'
      });
    }

    const doc = new ContactMessage({
      name,
      email,
      subject: subject || 'general',
      message,
      ipHash: hashIpAddress(getClientIp(req)),
      emailDispatched: false
    });

    await doc.save();

    let emailDispatched = false;
    try {
      await sendContactNotificationEmail({
        name,
        email,
        subject: subject || 'general',
        message,
        contactId: String(doc._id)
      });
      emailDispatched = true;
      doc.emailDispatched = true;
      await doc.save();
    } catch (emailErr) {
      console.warn('[Contact] Saved to DB but email dispatch failed:', emailErr.message);
    }

    return res.status(201).json({
      success: true,
      emailDispatched,
      message: emailDispatched
        ? 'Your message has been saved and forwarded to our support team.'
        : 'Your message has been recorded in our system. Automated email forwarding is unavailable right now; for urgent inquiries also email savezonix@gmail.com.'
    });
  } catch (err) {
    console.error('[Contact] Submission error:', err);
    return res.status(500).json({
      success: false,
      message: 'Failed to submit contact message. Please try again later.'
    });
  }
});

// GET /api/contact — Admin-only contact messages list
router.get('/', adminAuth, async (req, res) => {
  try {
    const messages = await ContactMessage.find().sort({ createdAt: -1 }).limit(100).lean();
    return res.json({ success: true, count: messages.length, messages });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to load contact messages' });
  }
});

// DELETE /api/contact/:id — Admin-only delete contact message
router.delete('/:id', adminAuth, async (req, res) => {
  try {
    const { id } = req.params;
    if (!mongoose.Types.ObjectId.isValid(id)) {
      return res.status(400).json({ success: false, message: 'Invalid contact message ID' });
    }
    const deleted = await ContactMessage.findByIdAndDelete(id);
    if (!deleted) {
      return res.status(404).json({ success: false, message: 'Contact message not found' });
    }
    return res.json({ success: true, message: 'Contact message deleted.' });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to delete contact message' });
  }
});

module.exports = router;
