# Secret Rotation & Production Credential Runbook

**Applies to:** SaveZonix Server (`server/`), Vercel Frontend (`client/`), MongoDB Atlas, Render/Cloud Env, Payment & Email Vendors (`SaveZonix-Web/` mirror included).  
**Important Rule:** Never commit real passwords, API keys, JWT secrets, or webhook secrets into git, source code, docs, or `.env.example`.

---

## 1. Secrets Requiring Rotation Before Public Launch (or After Any Suspected Exposure)

| Env Variable / Credential | Where Stored | Generation / Rotation Action |
| :--- | :--- | :--- |
| `JWT_SECRET` | Backend `.env` / Render | Generate a new 64-char random hex/base64 string (`node -e "console.log(require('crypto').randomBytes(32).toString('hex'))"`). |
| `OTP_SECRET` | Backend `.env` / Render | Generate a separate 64-char random hex string (used for OTP peppering and HMAC-SHA256 IP hashing). Note: rotating invalidates active OTPs and changes future IP hash outputs. |
| `STREAM_SECRET` | Backend `.env` / Render | Generate a separate 64-char random hex string (used by `server/utils/signedUrls.js`). |
| `ADMIN_KEY` | Backend `.env` / Render (optional CLI key) | Generate a new high-entropy >=32 char key if CLI automation uses `x-admin-key`, or leave unset to rely exclusively on DB-backed Admin JWTs. |
| `MONGO_URI` | Backend `.env` / Render | Create/rotate database user password in MongoDB Atlas -> Database Access, restrict IP allowlist in Network Access, and update `MONGO_URI`. |
| `SMTP_PASS` | Backend `.env` / Render | Revoke the existing Gmail App Password in Google Account -> Security -> App Passwords and generate a new one. |
| `BREVO_API_KEY` | Backend `.env` / Render | Revoke old API key in Brevo -> SMTP & API, generate a new key, and verify sender domain/email (`BREVO_SENDER_EMAIL`). |
| `RAZORPAY_KEY_ID` / `RAZORPAY_KEY_SECRET` | Backend `.env` / Render (or Admin Settings DB) | Generate fresh keys in Razorpay Dashboard. Keep `rzp_test_*` until ready; only set `rzp_live_*` alongside `ALLOW_LIVE_PAYMENTS=true`. |
| `RAZORPAY_WEBHOOK_SECRET` | Backend `.env` / Render | Rotate secret in Razorpay Dashboard -> Webhooks and update `RAZORPAY_WEBHOOK_SECRET` atomically. |
| `GOOGLE_CLIENT_ID` | Backend `.env` / Render | Verify OAuth Client ID / rotated client secret in Google Cloud Console -> APIs & Services -> Credentials. |
| `YOUTUBE_COOKIE` | Backend `.env` / Render or Admin Engine Tab | Refresh/replace from an isolated non-personal test session if rotated; never commit to git. |
| Admin User Password | MongoDB `User` collection | Change via `/dashboard` (`POST /api/auth/change-password`) or re-hash with `bcryptjs` (`genSalt(10)`) and increment `tokenVersion`. |

---

## 2. Force-Revoke All Active JWT Sessions After Secret Rotation

Because `server/middleware/auth.js` verifies both `JWT_SECRET` and `(decoded.tokenVersion ?? 0) === (user.tokenVersion ?? 0)`:
1. Updating `JWT_SECRET` in Render/server immediately invalidates all previously issued JWTs on process restart.
2. If you only want to revoke sessions for specific or all users without changing `JWT_SECRET`, run in MongoDB shell (`mongosh`):
   ```javascript
   // Revoke sessions for all users (run manually only when intended)
   db.users.updateMany({}, { $inc: { tokenVersion: 1 } });
   ```

---

## 3. Legacy PII Database Cleanup Procedure (`scripts/strip-pii.js`)

Run a read-only audit first (safe, zero writes):
```bash
node scripts/strip-pii.js
```
Review the printed counts for `DownloadHistory`, `UsageLog`, `Feedback`, and `AuditLog`. Only when confirmed and backed up, execute the permanent cleanup:
```bash
node scripts/strip-pii.js --apply
```

---

## 4. Private -> Public Access Cutover Verification
1. Verify `[TODO: ...]` business, GST, phone, address, Grievance Officer, refund window, retention days, and DB region fields are filled across:
   - `client/src/components/LegalPage.jsx`
   - `client/src/components/Footer.jsx`
   - `client/src/components/ContactPage.jsx`
   - (and identical `SaveZonix-Web/` mirrors)
2. Set `RETENTION_DAYS_*` env vars to match the published Privacy Policy retention schedule.
3. Follow every item in `docs/GO_PUBLIC_CHECKLIST.md` and `docs/DARK_PATTERN_SELF_AUDIT.md` before changing `PRIVATE_MODE=false` or `ALLOW_LIVE_PAYMENTS=true`.
