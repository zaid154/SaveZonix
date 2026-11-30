# SaveZonix Initial Security Reconnaissance

**Status:** Initial findings were recorded before code changes. The remediation below followed; no runtime probing was performed.  
**Scope:** Local repository only (`server/`, `client/`, `extension/`, `desktop/`, deployment files and the mirrored `SaveZonix-Web/` tree). No deployed host, third-party service, production account, or database was contacted.

## Architecture and attack surface

- **Web client:** React 18 / Vite SPA in `client/`; admin and user views are client-side and must rely on API authorization.
- **Backend:** Node.js / Express 4 API and Socket.IO in `server/`; MongoDB/Mongoose models, OTP/email flows, Razorpay payments, media resolution/downloads, FFmpeg, and optional Upstash rate-limit storage.
- **Other deliverables:** Chrome Manifest V3 extension (`extension/`), Electron desktop app (`desktop/`), Vercel configuration, and a second apparent mirror at `SaveZonix-Web/`.
- **API groups discovered:** `/api/auth`, `/api/app-config`, `/api/admin`, `/api/payment`, `/api/playlist`, `/api/downloads`, `/api/plans`, `/api/feedback`, `/api/contact`, `/api/extension-updates.xml`, telemetry, and public health routes. Admin routes consistently attach `adminAuth` in the inspected route declarations. User download/history routes have authentication behavior dependent on `PRIVATE_MODE` and per-route ownership checks.
- **High-risk workflows:** registration/login/OTP/reset/profile/deletion; admin settings/user/plan/coupon/refund actions; Razorpay order and verification/webhook; URL-based media resolution/proxying; signed file downloads and Socket.IO task rooms; extension update and desktop packaging.
- **Uploads:** No conventional user file-upload endpoint or upload middleware was identified in this pass. The backend creates media files from remotely resolved streams.
- **AI:** No backend AI service/tool integration was identified in the inspected server tree. The admin UI contains an AI advisor view; its data path remains to be confirmed.
- **Secrets/config:** `.env.example` documents database, JWT/OTP/stream, admin, payment, email, OAuth, and Redis settings. `.env` exists locally but was deliberately not opened or copied into this report. Git reports `.env` is not tracked; `.env.example` is tracked.

## Initial finding

### SZX-001 — Database connection string is written to logs

- **Status:** Confirmed by static code inspection; no log sink was accessed.
- **Severity:** Medium (could become High where operational logs are broadly accessible or retained/exported).
- **Location:** `server/server.js`, MongoDB connection success handler (line 295 at time of review).
- **Evidence:** The success log interpolates the full `MONGO_URI`. MongoDB URIs commonly include a username and password.
- **Attack scenario / impact:** Anyone able to read application logs, log exports, or diagnostic bundles may obtain database credentials and use them to access or alter stored user, payment, and operational records, subject to database network controls.
- **Root cause:** Logging a secret-bearing configuration value rather than a redacted host/database identifier.
- **Recommended fix:** Remove the URI from logs; log only a safe connection state and, if needed, a non-secret database name. Review retained logs and rotate the database credential if the URI has already been exposed to an untrusted audience.
- **Verification:** Updated both maintained copies and ran the regression check below; no production database connection was made.

## Review targets and unverified risks

These are follow-up targets, not confirmed vulnerabilities:

1. `adminAuth` supports an optional `x-admin-key`; assess key strength/configuration, exposure through logs/client code, and operational need.
2. The rate limiter falls back to per-process memory when Redis is absent or errors. In multi-instance deployments this can weaken aggregate limits; inspect deployment topology and failure behavior.
3. CORS explicitly accepts any `chrome-extension://` and `moz-extension://` origin. Assess whether extension callers need credentialed access and whether a narrower extension policy is possible.
4. `GET /api/health` and `/api/system/health` reveal database state, connected-client count, uptime, and media warmup metadata; assess whether this detail is necessary publicly.
5. URL validation, DNS resolution, redirects, and the final network fetch in the media resolver/proxy path require end-to-end review for SSRF and DNS-rebinding gaps.
6. Payment verification, coupon reservation/refund handling, user ownership, and token invalidation need workflow-level review and isolated synthetic-data tests.
7. The root and `SaveZonix-Web/` trees may be maintained as deployment mirrors. Drift can leave a fix unapplied to the deployed copy; identify the actual deployment root before remediation.
8. Dependency advisories, frontend rendering sinks, desktop hardening, extension permissions, and rate/resource ceilings have not yet been tested.

## Test boundaries

No network scan, live API request, load test, payment action, email send, destructive operation, or production data access was performed. This document records the initial findings before any code remediation, as requested. Subsequent testing should use local/staging services, synthetic accounts/data, low request rates, and non-destructive workflows.

## Remediation completed after initial findings were recorded

- **SZX-001 fixed (Server + Seed scripts):** `server/server.js`, `server/seeds/seedDatabase.js`, `server/seeds/seedDefaultPlans.js` (and all `SaveZonix-Web/server/` mirrors) now log MongoDB status messages only, never `MONGO_URI`.
- **Target #1 (`x-admin-key` hardening):** Added failed-key brute-force lockout in `server/middleware/auth.js` and `server/middleware/rateLimiter.js` (8 invalid attempts per 15 minutes per IP return `429`), using SHA-256 constant-time comparison and enforcing strong (`>= 16` chars, non-default) `ADMIN_KEY` validation via `server/config/env.js`. Eliminated a circular dependency between `auth.js` and `rateLimiter.js` by moving `getClientIp` into `server/utils/sanitize.js`.
- **Target #3 (Extension CORS scoping):** Removed permissive `moz-extension://` origin wildcard; enforced strict 32-char Chrome extension ID syntax (`chrome-extension://[a-p]{32}`), optional `ALLOWED_EXTENSION_IDS` pinning, Socket.IO restriction away from unpinned extension origins, and denial of extension CORS on `/api/auth`, `/api/admin`, and `/api/payment`.
- **Target #4 (Public health minimization):** `GET /api/health` and `/api/system/health` now return minimal `{ app, status, version, timestamp }` only, withholding `uptime`, `dbState`, `connectedClients`, and `mediaWarmup` client lists from unauthenticated callers.
- **Target #5 (SSRF & DNS-rebinding defense):** Added DNS-pinned `createPinnedLookup` and `safeExternalFetch` (manual redirect hop validation) in `server/utils/ssrfGuard.js`; applied pinned lookup in `downloadController.js` (`pipeRemoteStream`) and `TurboDownloader.js`; applied redirect validation in `MediaResolver.js`; restricted `FFmpegService.js` (`muxStreamToResponse`) to `ALLOWED_PROXY_HOSTS` + `-protocol_whitelist http,https,tcp,tls,pipe`.
- **Target #7 (Mirror parity verified):** Verified `server/` <-> `SaveZonix-Web/server/`, `client/src/` <-> `SaveZonix-Web/client/src/`, and `desktop/` <-> `SaveZonix-Web/desktop/` remain synchronized cleanly after remediation.
- **Regression & live control verification:**
  - `node server/test_security_logging.js` passed (scans all non-test server & seed `.js` files across both copies).
  - `node server/test_security_controls.js` & `node SaveZonix-Web/server/test_security_controls.js` passed (SSRF & DNS-pinned lookup, HMAC proxy signature check, minimal `/api/health`, extension CORS denial/allow checks, valid `ADMIN_KEY` + 8-failure `429` lockout, unauthenticated checkout rejection).
  - `node server/test_plans_and_limits.js` & `node SaveZonix-Web/server/test_plans_and_limits.js` passed (`4/4` tests).
  - `npm audit --omit=dev` across root, `server/`, `client/`, and `desktop/` reported `0` vulnerabilities.
- **Credential exposure response:** Repository inspection showed `.env` is ignored and not tracked. Rotate any MongoDB Atlas credential whose prior `MONGO_URI` may have appeared in historical deployment logs accessible outside trusted operators.

## Additional static review notes

- Payment order creation and verification require authenticated users; verification checks order ownership, validates the Razorpay HMAC signature, derives the plan from the stored payment record, and uses a compare-and-set update to prevent duplicate plan activation. The webhook validates a raw-body HMAC before processing.
- The proxy-stream path requires an HMAC-signed URL, constrains hosts, checks DNS targets, pins validated public IPs across socket lookups (`createPinnedLookup`), and revalidates redirects with a maximum redirect depth.
- Rate limits use Upstash when configured and per-process memory otherwise (including the `8` attempts / `15m` invalid `x-admin-key` lockout). Multi-instance aggregate enforcement when Upstash is absent remains deployment-dependent.
- Verified locally with `node server/test_security_logging.js`, `node server/test_security_controls.js`, `node server/test_plans_and_limits.js` (and `SaveZonix-Web/server/` mirrors), plus `npm audit --omit=dev` across root, `server/`, `client/`, and `desktop/`. Full end-to-end staging tests against live MongoDB Atlas and Razorpay sandbox still require configured staging credentials.

### SZX-002 — Public health endpoint discloses internal runtime state (Fixed Locally)

- **Status:** Confirmed earlier (`2026-11-30`) and **Fixed Locally** in both `server/server.js` and `SaveZonix-Web/server/server.js`.
- **Severity:** Low.
- **Evidence:** Previous anonymous response included database connectivity, connected Socket.IO client count, uptime, and media warmup state/client labels. No user data or credentials were present in the response.
- **Remediation Applied:** Reduced public `GET /api/health` and `GET /api/system/health` responses strictly to `{ app, status, version, timestamp }`; detailed diagnostics remain behind `adminAuth` on `/api/admin/diagnostics`.
- **Verification:** Verified against the local Express app in `server/test_security_controls.js` (`PASS 3`) and `SaveZonix-Web/server/test_security_controls.js`. Live Render deployment updates after push to `main`.
