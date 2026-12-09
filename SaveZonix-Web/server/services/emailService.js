const crypto = require('crypto');
const nodemailer = require('nodemailer');
const mongoose = require('mongoose');
const EmailLog = require('../models/EmailLog');
const { ResilientCache } = require('../utils/cache');
const { escapeHtml, sanitizeHttpUrl } = require('../utils/sanitize');

let cachedTransporter = null;
let lastConfigHash = '';

const brevoSenderCache = new ResilientCache({
  name: 'brevo-sender',
  maxEntries: 10,
  defaultTtlMs: 30 * 60 * 1000,
  defaultStaleTtlMs: 25 * 60 * 1000,
  jitterRatio: 0.1
});

function getBrevoCacheKey(apiKey) {
  const hash = crypto.createHash('sha256').update(String(apiKey || '')).digest('hex').slice(0, 16);
  return `brevo-sender:${hash}`;
}

function getEmailConfig() {
  const smtpUser = (process.env.SMTP_USER || process.env.SMTP_EMAIL || '').trim();
  const smtpPass = (process.env.SMTP_PASS || process.env.SMTP_PASSWORD || '').trim();
  const smtpHost = (process.env.SMTP_HOST || process.env.SMTP_SERVER || 'smtp.gmail.com').trim();
  const smtpPort = Number(process.env.SMTP_PORT) || 587;
  const smtpFrom = (process.env.SMTP_FROM || (smtpUser ? `SaveZonix <${smtpUser}>` : '')).trim();
  const brevoKey = (process.env.BREVO_API_KEY || '').trim();
  const brevoSender = (process.env.BREVO_SENDER_EMAIL || '').trim();

  return { smtpUser, smtpPass, smtpHost, smtpPort, smtpFrom, brevoKey, brevoSender };
}

/**
 * Resolve a validated sender address registered in the Brevo account with Singleflight coalescing.
 */
async function resolveBrevoSender(config) {
  if (config.brevoSender) {
    return config.brevoSender;
  }

  const cacheKey = getBrevoCacheKey(config.brevoKey);
  const resolved = await brevoSenderCache.getOrLoad(
    cacheKey,
    async () => {
      try {
        const res = await fetch('https://api.brevo.com/v3/senders', {
          headers: {
            accept: 'application/json',
            'api-key': config.brevoKey,
          },
          signal: AbortSignal.timeout(4000),
        });

        if (res.ok) {
          const data = await res.json().catch(() => ({}));
          const activeSenders = (data?.senders || []).filter((s) => s.active && s.email);
          const preferred =
            activeSenders.find((s) => !s.email.toLowerCase().endsWith('@gmail.com')) ||
            activeSenders[0];

          if (preferred?.email) {
            return preferred.email.trim();
          }
        }
      } catch (err) {
        console.warn('[Email Service] Could not query Brevo /v3/senders:', err.message);
      }
      return null;
    },
    { skipCacheIf: (val) => !val }
  );

  if (resolved) return resolved;
  return (process.env.ADMIN_EMAIL || config.smtpUser || '').trim();
}

function getTransporter(config) {
  const hash = `${config.smtpHost}:${config.smtpPort}:${config.smtpUser}:${config.smtpPass}`;
  if (cachedTransporter && lastConfigHash === hash) {
    return cachedTransporter;
  }

  const isGmail =
    config.smtpHost === 'smtp.gmail.com' ||
    (config.smtpUser && config.smtpUser.endsWith('@gmail.com'));

  if (isGmail) {
    cachedTransporter = nodemailer.createTransport({
      service: 'gmail',
      auth: { user: config.smtpUser, pass: config.smtpPass },
      connectionTimeout: 10000,
      greetingTimeout: 10000,
      socketTimeout: 15000,
    });
  } else {
    cachedTransporter = nodemailer.createTransport({
      host: config.smtpHost,
      port: config.smtpPort,
      secure: config.smtpPort === 465,
      auth: { user: config.smtpUser, pass: config.smtpPass },
      connectionTimeout: 10000,
      greetingTimeout: 10000,
      socketTimeout: 15000,
    });
  }

  lastConfigHash = hash;
  return cachedTransporter;
}

/**
 * Log dispatch telemetry to MongoDB EmailLog collection asynchronously
 */
async function recordTelemetry({ recipient, templateType, channel, status, latencyMs, errorMessage, messageId }) {
  try {
    if (mongoose.connection?.readyState !== 1) {
      return; // Skip telemetry if DB is not actively connected
    }
    const log = new EmailLog({
      recipient: (recipient || '').toLowerCase().trim(),
      templateType: templateType || 'register_otp',
      channel: channel || 'unknown',
      status: status || 'delivered',
      latencyMs: latencyMs || 0,
      errorMessage: errorMessage || null,
      messageId: messageId || null
    });
    await log.save();
  } catch (err) {
    console.error('[Telemetry Error] Failed to record email log:', err.message);
  }
}

/**
 * Core dispatch engine with smart channel selection:
 * On cloud platforms (Render, Heroku, etc.) where outbound SMTP ports 465/587
 * are blocked, Brevo REST API (HTTPS port 443) is tried FIRST to avoid a 10s
 * SMTP timeout that can cause the HTTP request to time out before the email is sent.
 * On local/dev environments, Gmail SMTP is tried first for instant inbox delivery.
 */
async function sendEmail({ to, subject, text, html, templateType = 'register_otp' }) {
  const config = getEmailConfig();
  const errors = [];
  const start = Date.now();

  // Detect cloud hosting where outbound SMTP is typically blocked
  const isCloudHosted = !!(process.env.RENDER || process.env.RENDER_SERVICE_ID ||
    process.env.HEROKU || process.env.DYNO || process.env.RAILWAY_ENVIRONMENT ||
    process.env.FLY_APP_NAME || process.env.VERCEL);

  // On cloud: Brevo first → Gmail SMTP fallback
  // On local: Gmail SMTP first → Brevo fallback
  const channels = isCloudHosted
    ? ['brevo', 'smtp']
    : ['smtp', 'brevo'];

  for (const channel of channels) {
    if (channel === 'smtp' && config.smtpUser && config.smtpPass) {
      try {
        const tx = getTransporter(config);
        const from = config.smtpFrom || `SaveZonix <${config.smtpUser}>`;
        console.log(`[Email Service] Dispatching via Gmail SMTP to ${to}`);
        const info = await tx.sendMail({
          from,
          to: to.trim(),
          subject,
          text,
          html
        });
        const latencyMs = Date.now() - start;
        console.log(`[Email Service] Gmail SMTP delivered successfully (${latencyMs}ms): ${info.messageId}`);

        recordTelemetry({
          recipient: to,
          templateType,
          channel: 'gmail_smtp',
          status: 'delivered',
          latencyMs,
          messageId: info.messageId
        });

        return { success: true, provider: 'gmail-smtp', messageId: info.messageId, latencyMs };
      } catch (err) {
        console.error(`[Email Service] Gmail SMTP failed to ${to}:`, err.message);
        errors.push(`Gmail SMTP (${err.message})`);
      }
    }

    if (channel === 'brevo' && config.brevoKey) {
      try {
        const senderEmail = await resolveBrevoSender(config);
        console.log(`[Email Service] Dispatching via Brevo REST API to ${to} (from: ${senderEmail})`);

        const res = await fetch('https://api.brevo.com/v3/smtp/email', {
          method: 'POST',
          headers: {
            accept: 'application/json',
            'api-key': config.brevoKey,
            'content-type': 'application/json',
          },
          body: JSON.stringify({
            sender: { name: 'SaveZonix', email: senderEmail },
            to: [{ email: to.trim() }],
            subject,
            textContent: text,
            htmlContent: html,
          }),
          signal: AbortSignal.timeout(10000),
        });

        if (!res.ok) {
          brevoSenderCache.invalidate(getBrevoCacheKey(config.brevoKey));
          const errData = await res.json().catch(() => ({}));
          const detailedMsg = errData.message || errData.code || `Brevo HTTP ${res.status}`;
          throw new Error(detailedMsg);
        }

        const data = await res.json().catch(() => ({}));
        const latencyMs = Date.now() - start;
        console.log(`[Email Service] Brevo API delivered successfully (${latencyMs}ms): ${data?.messageId}`);

        recordTelemetry({
          recipient: to,
          templateType,
          channel: 'brevo_api',
          status: 'delivered',
          latencyMs,
          messageId: data?.messageId
        });

        return { success: true, provider: 'brevo-api', messageId: data?.messageId, latencyMs };
      } catch (err) {
        console.error(`[Email Service] Brevo API failed to ${to}:`, err.message);
        errors.push(`Brevo API (${err.message})`);
      }
    }
  } // end for-loop over channels

  const latencyMs = Date.now() - start;
  const errorSummary = `Email delivery failed via all configured channels: ${errors.join('; ')}`;
  console.error(`[Email Service] FATAL: ${errorSummary}`);

  recordTelemetry({
    recipient: to,
    templateType,
    channel: 'unknown',
    status: 'failed',
    latencyMs,
    errorMessage: errorSummary
  });

  const deliveryError = new Error(errorSummary);
  deliveryError.status = 503;
  throw deliveryError;
}

// Generate cryptographically random 6-digit OTP
function generateOtp() {
  return crypto.randomInt(100000, 1000000).toString();
}

/**
 * Generate branded enterprise HTML template with Monospace Code & 1-Click Magic Link
 */
function buildOtpEmailHtml({ code, title, action, isReset, magicLink }) {
  const safeTitle = escapeHtml(title);
  const safeAction = escapeHtml(action);
  const safeCode = escapeHtml(code);
  const safeMagicLink = magicLink ? escapeHtml(sanitizeHttpUrl(magicLink)) : '';
  const eyebrow = isReset ? 'ACCOUNT SECURITY' : 'ACCOUNT VERIFICATION';
  const magicButtonText = isReset ? 'Reset Password in 1-Click' : 'Verify Account in 1-Click';
  const footerNotice = isReset
    ? 'If you did not request a password reset, you can safely ignore this email. Your password will remain unchanged.'
    : 'If you did not create a SaveZonix account, you can safely ignore this email.';

  return `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>${safeTitle}</title>
</head>
<body style="margin:0;padding:0;background-color:#f8fafc;color:#1e293b;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;-webkit-font-smoothing:antialiased;">
  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="background-color:#f8fafc;padding:44px 16px;">
    <tr><td align="center">
      <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="width:100%;max-width:500px;text-align:left;">
        
        <!-- Header Brand -->
        <tr>
          <td style="padding:0 4px 20px;">
            <table role="presentation" cellspacing="0" cellpadding="0" border="0">
              <tr>
                <td style="vertical-align:middle;padding-right:10px;">
                  <div style="width:30px;height:30px;border-radius:8px;background:#0284c7;text-align:center;line-height:30px;font-weight:800;color:#ffffff;font-size:15px;">S</div>
                </td>
                <td style="vertical-align:middle;">
                  <span style="font-size:19px;font-weight:800;letter-spacing:-0.5px;color:#0f172a;">SaveZonix</span>
                </td>
              </tr>
            </table>
          </td>
        </tr>

        <!-- Main Card -->
        <tr>
          <td style="background-color:#ffffff;border:1px solid #e2e8f0;border-radius:14px;padding:34px 30px;box-shadow:0 4px 14px rgba(15,23,42,0.04);">
            <div style="color:#0284c7;font-size:11px;font-weight:700;letter-spacing:1px;text-transform:uppercase;margin-bottom:10px;">${eyebrow}</div>
            <h1 style="margin:0 0 12px;color:#0f172a;font-size:23px;font-weight:700;line-height:1.3;letter-spacing:-0.4px;">${safeTitle}</h1>
            <p style="margin:0 0 22px;color:#475569;font-size:14.5px;line-height:1.6;">Use the 6-digit verification code below to ${safeAction}. This code is valid for 10 minutes.</p>
            
            <!-- Monospace OTP Box -->
            <div style="margin:22px 0;padding:20px 16px;background-color:#f0f9ff;border:1px solid #bae6fd;border-radius:10px;text-align:center;">
              <div style="margin-bottom:8px;color:#0369a1;font-size:11px;font-weight:700;letter-spacing:0.8px;text-transform:uppercase;">One-Time Verification Code</div>
              <div style="color:#0f172a;font-family:-apple-system,BlinkMacSystemFont,'SF Mono',Consolas,'Liberation Mono',Menlo,monospace;font-size:34px;font-weight:800;letter-spacing:10px;line-height:1;margin:8px 0;">${safeCode}</div>
              <div style="color:#64748b;font-size:12px;margin-top:6px;">Expires in 10 minutes • Do not share this code with anyone</div>
            </div>

            <!-- 1-Click Magic Link Button (If available) -->
            ${safeMagicLink ? `
            <div style="text-align:center;margin:26px 0 18px;">
              <div style="margin-bottom:12px;font-size:12px;font-weight:600;color:#94a3b8;text-transform:uppercase;letter-spacing:0.5px;">Or verify instantly with one click</div>
              <a href="${safeMagicLink}" target="_blank" style="display:inline-block;background-color:#0284c7;color:#ffffff;font-weight:600;font-size:13.5px;padding:12px 26px;border-radius:8px;text-decoration:none;letter-spacing:0.2px;">
                ${magicButtonText}
              </a>
            </div>
            ` : ''}

            <div style="margin-top:26px;padding-top:18px;border-top:1px solid #f1f5f9;color:#64748b;font-size:12.5px;line-height:1.6;">
              ${footerNotice}
            </div>
          </td>
        </tr>

        <!-- Security Footer -->
        <tr>
          <td style="padding:22px 12px 0;color:#94a3b8;font-size:12px;line-height:1.6;text-align:center;">
            SaveZonix Universal Media Platform • Automated security notification<br/>
            © 2026 SaveZonix. All rights reserved.
          </td>
        </tr>
      </table>
    </td></tr>
  </table>
</body>
</html>`;
}

/**
 * Send OTP Email with Dual-Failover (Gmail SMTP + Brevo REST API)
 */
async function sendOtpEmail(to, code, purpose, magicLink = null) {
  const isReset = purpose === 'reset';
  const action = isReset ? 'reset your SaveZonix password' : 'verify your SaveZonix email address';
  const title = isReset ? 'Reset Your Password' : 'Verify Your Email';
  const subject = isReset ? 'SaveZonix: Password reset code' : 'SaveZonix: Your verification code';
  const templateType = isReset ? 'reset_otp' : 'register_otp';

  const text = [
    `SaveZonix — ${title}\n`,
    `Use this one-time code to ${action}: ${code}`,
    magicLink ? `Or click here to verify instantly: ${magicLink}` : '',
    'This code expires in 10 minutes and can only be used once.',
    'If you did not request this code, you can safely ignore this email.'
  ].filter(Boolean).join('\n\n');

  const html = buildOtpEmailHtml({ code, title, action, isReset, magicLink });

  return await sendEmail({ to, subject, text, html, templateType });
}

/**
 * Send Post-Action Security Notification Email (e.g. after password changed)
 */
async function sendSecurityAlertEmail(to, actionName, reqDetails = {}) {
  const safeAction = escapeHtml(actionName || 'Security update');
  const subject = `SaveZonix: Account security notice (${String(actionName || 'Security update').replace(/[\r\n]/g, '')})`;
  const timestamp = new Date().toUTCString();
  const ip = reqDetails.ip || 'Unknown IP';
  const userAgent = reqDetails.userAgent || 'Unknown Device/Browser';
  const safeIp = escapeHtml(ip);
  const safeUa = escapeHtml(userAgent);

  const text = `Security Notice for your SaveZonix Account:\n\nAction: ${actionName}\nDate & Time: ${timestamp}\nIP Address: ${ip}\nDevice: ${userAgent}\n\nIf this was you, no action is needed. If you did not make this change, please reset your password immediately.`;

  const html = `<!doctype html>
<html lang="en">
<body style="margin:0;padding:40px 16px;background-color:#f8fafc;color:#1e293b;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;">
  <div style="max-width:500px;margin:0 auto;background-color:#ffffff;border:1px solid #e2e8f0;border-radius:14px;padding:32px 28px;box-shadow:0 4px 14px rgba(15,23,42,0.04);">
    <div style="color:#0284c7;font-size:11px;font-weight:700;letter-spacing:1px;text-transform:uppercase;margin-bottom:8px;">SECURITY NOTICE</div>
    <h2 style="color:#0f172a;font-size:22px;font-weight:700;margin:0 0 12px 0;">Account Activity Alert</h2>
    <p style="color:#475569;font-size:14.5px;line-height:1.6;margin:0 0 20px 0;">Your SaveZonix account recently had a security update: <strong>${safeAction}</strong>.</p>
    <div style="background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:10px;padding:16px;margin:20px 0;font-size:13px;color:#64748b;line-height:1.8;">
      <div><strong style="color:#334155;">Timestamp:</strong> ${escapeHtml(timestamp)}</div>
      <div><strong style="color:#334155;">IP Address:</strong> ${safeIp}</div>
      <div><strong style="color:#334155;">Device / Browser:</strong> ${safeUa}</div>
    </div>
    <p style="color:#64748b;font-size:13px;line-height:1.5;margin:0 0 12px 0;">If you initiated this change, no further action is required.</p>
    <p style="color:#dc2626;font-size:13px;font-weight:600;line-height:1.5;margin:0;">If you did not perform this action, please reset your password immediately to protect your account.</p>
  </div>
  <div style="max-width:500px;margin:20px auto 0;color:#94a3b8;font-size:12px;text-align:center;">
    © 2026 SaveZonix. All rights reserved.
  </div>
</body>
</html>`;

  return await sendEmail({ to, subject, text, html, templateType: 'security_alert' });
}

/**
 * Diagnostic Email Dispatcher for testing setup
 */
async function testEmailDelivery(targetEmail) {
  const to = (targetEmail || '').trim();
  if (!to) throw new Error('Target email is required');
  const subject = 'SaveZonix: Email delivery test';
  const text = `This is a live test email from SaveZonix Cloud Engine.\nTimestamp: ${new Date().toISOString()}`;
  const html = `<!doctype html>
<html>
<body style="margin:0;padding:40px 16px;background-color:#f8fafc;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;">
  <div style="max-width:500px;margin:0 auto;background-color:#ffffff;border:1px solid #e2e8f0;border-radius:14px;padding:32px 28px;box-shadow:0 4px 14px rgba(15,23,42,0.04);">
    <h2 style="color:#0f172a;margin-top:0;">SaveZonix Delivery Test</h2>
    <p style="color:#475569;font-size:14.5px;line-height:1.6;">Your SaveZonix email delivery pipeline is fully functional and delivering messages.</p>
    <p style="font-size:12.5px;color:#94a3b8;margin-top:16px;">Timestamp: ${new Date().toISOString()}</p>
  </div>
</body>
</html>`;

  return await sendEmail({ to, subject, text, html, templateType: 'test_diagnostic' });
}

/**
 * Forward validated contact form inquiry to support inbox
 */
async function sendContactNotificationEmail({ name, email, subject, message, contactId }) {
  const supportInbox = (process.env.SUPPORT_EMAIL || process.env.ADMIN_EMAIL || 'savezonix@gmail.com').trim();
  const safeSubjectTag = String(subject || 'general').replace(/[\r\n]/g, '').slice(0, 80);
  const mailSubject = `SaveZonix Contact [${safeSubjectTag}] from ${String(name || 'User').replace(/[\r\n]/g, '').slice(0, 80)}`;
  const timestamp = new Date().toUTCString();

  const text = [
    `New SaveZonix Contact Inquiry (${safeSubjectTag})`,
    `Reference ID: ${contactId || 'N/A'}`,
    `From: ${name} <${email}>`,
    `Submitted At: ${timestamp}`,
    '',
    'Message:',
    message
  ].join('\n');

  const html = `<!doctype html>
<html lang="en">
<body style="margin:0;padding:32px 16px;background-color:#f8fafc;color:#1e293b;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;">
  <div style="max-width:560px;margin:0 auto;background-color:#ffffff;border:1px solid #e2e8f0;border-radius:14px;padding:28px;">
    <div style="color:#0284c7;font-size:11px;font-weight:700;letter-spacing:1px;text-transform:uppercase;margin-bottom:8px;">CONTACT SUBMISSION • ${escapeHtml(safeSubjectTag)}</div>
    <h2 style="color:#0f172a;font-size:20px;margin:0 0 14px 0;">New Support / Grievance Inquiry</h2>
    <div style="background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:10px;padding:14px;margin-bottom:16px;font-size:13px;line-height:1.7;">
      <div><strong>Ref ID:</strong> ${escapeHtml(contactId || 'N/A')}</div>
      <div><strong>Name:</strong> ${escapeHtml(name)}</div>
      <div><strong>Email:</strong> ${escapeHtml(email)}</div>
      <div><strong>Category:</strong> ${escapeHtml(safeSubjectTag)}</div>
      <div><strong>Submitted:</strong> ${escapeHtml(timestamp)}</div>
    </div>
    <div style="white-space:pre-wrap;font-size:14px;line-height:1.6;color:#334155;">${escapeHtml(message)}</div>
  </div>
</body>
</html>`;

  return await sendEmail({ to: supportInbox, subject: mailSubject, text, html, templateType: 'contact_message' });
}

module.exports = {
  generateOtp,
  getEmailConfig,
  resolveBrevoSender,
  sendEmail,
  sendOtpEmail,
  sendSecurityAlertEmail,
  testEmailDelivery,
  sendContactNotificationEmail
};
