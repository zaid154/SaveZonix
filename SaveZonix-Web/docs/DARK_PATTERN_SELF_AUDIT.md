# CCPA Dark Patterns Self-Audit (India Consumer Protection Guidelines, 2023)

**Audit Date:** `2026-11-28`  
**Branch / Scope:** `full-fix` (`client/`, `server/`, `extension/`, `SaveZonix-Web/`)  
**Regulatory Reference:** Central Consumer Protection Authority (CCPA) *Guidelines for Prevention and Regulation of Dark Patterns, 2023* (all 13 specified dark patterns).  
**Owner / Reviewer:** `[TODO: Business Legal Name]` / `[TODO: Grievance Officer Name]`  

---

## Summary Result

All 13 CCPA-defined dark patterns were audited across the web frontend, payment checkout flow, consent UI, server API, and unpacked browser extension. Prior honesty gaps (fake `4.9/12500` schema ratings, unimplemented platform cards on the web app, static tier price/quota mismatches, and an external third-party Chrome Web Store redirect link) were remediated across Phases 1–7 on branch `full-fix`.

---

## 13-Point CCPA Self-Audit Matrix

| # | CCPA Dark Pattern | Status | Verified Codebase Evidence |
| :-: | :--- | :--- | :--- |
| 1 | **False Urgency** | **Compliant** | Zero fake countdown timers, artificial `"only X spots left"` scarcity banners, or fabricated `"N users viewing"` counters appear in `Pricing.jsx`, `PricingPage.jsx`, `UpgradeVipModal.jsx`, `Hero.jsx`, or `DownloadStudio.jsx`. |
| 2 | **Basket Sneaking** | **Compliant** | Required consent (`ageAndTermsAccepted`) and optional marketing (`marketingOptIn`) checkboxes initialize to `false` (unchecked) in `AuthModal.jsx`, `PricingPage.jsx`, and `UpgradeVipModal.jsx`. No pre-selected add-ons or extras are bundled at checkout. |
| 3 | **Confirm Shaming** | **Compliant** | Opt-in labels use neutral `(optional)` wording; modal dismissal uses straightforward `Done / Close` and close controls without guilt-inducing copy. |
| 4 | **Forced Action** | **Compliant** | `marketingOptIn` is strictly optional for both registration (`/api/auth/send-register-otp`) and checkout (`/api/payment/create-order`). Content permission confirmation (`userPermittedConfirmed`) is bypassed automatically whenever `ContentPolicy.js` detects a verified Creative Commons license. |
| 5 | **Subscription Trap** | **Compliant** | Paid VIP passes use one-time Razorpay Orders (`server/routes/payment.js`), not recurring mandates/auto-debits. Expired passes downgrade cleanly via `subscriptionService.js`. Self-serve JSON data export (`GET /api/auth/my-data`) and account erasure (`POST /api/auth/delete-account`) are directly available inside `UserDashboard.jsx`. |
| 6 | **Interface Interference** | **Compliant** | `PricingPage.jsx` (`billingCycle = 'monthly'`) and `UpgradeVipModal.jsx` (`selectedPlan = 'monthly'`) default to Monthly billing rather than locking users into Annual plans. Tier callouts (`MOST POPULAR`, `Best Value`, `Founder Pass`) label card positioning without hiding Free/Monthly paths. |
| 7 | **Bait and Switch** | **Compliant (Remediated)** | Phase 1 & Phase 7 removed unimplemented web platform cards (`Instagram`, `TikTok`, `Facebook`, `Vimeo`, `Dailymotion`) from `SupportedPlatforms.jsx`, wired real `AppConfig` quotas/prices (`freeDailyLimit`, `freeMaxQuality`, `vipMonthlyPriceINR`), removed hardcoded `4.9/12500` schema ratings (`client/index.html`), and gated extension platform adapters off behind `ENABLE_PLATFORM_ADAPTERS: false` (`extension/src/content/content.js`). |
| 8 | **Drip Pricing** | **Compliant** | Displayed INR plan prices come directly from the server `Plan` collection (`server/routes/payment.js` charges `Plan.priceINR` minus validated promo coupons) with zero hidden handling, packing, or convenience fees added later. Test gateway mode displays an explicit banner (`"Demo mode: no real money will be charged."`) and startup fails closed if `rzp_live_*` keys are present without `ALLOW_LIVE_PAYMENTS=true`. |
| 9 | **Disguised Advertisement** | **Compliant (Remediated)** | Phase 7 removed the unrelated third-party Chrome Web Store URL (`adblock-for-youtube`) from `AppConfig.js`, `routes/config.js`, `seedDatabase.js`, `App.jsx`, `Navbar.jsx`, and `EngineTab.jsx`. `ExtensionInstallModal.jsx` truthfully instructs local unpacked developer setup (`chrome://extensions`). GA4/ad trackers are removed. |
| 10 | **Nagging** | **Compliant** | No repetitive interruptive popups run during normal flows; `FreeTrialGatekeeperModal.jsx` triggers only when quota limits are reached and can be closed cleanly. |
| 11 | **Trick Question** | **Compliant** | Consent checkboxes use direct plain-English opt-in statements (`"I confirm I am 18+ and agree..."`, `"I want to receive product updates..."`) with no double negatives. |
| 12 | **SaaS Billing** | **Compliant** | `LegalPage.jsx` (`/terms` and `/refund`) clearly states that all VIP passes are fixed-duration one-time purchases with zero silent trial-to-paid conversions or auto-renewals. |
| 13 | **Rogue Malware** | **Compliant (Audited)** | No fake virus/security warnings appear anywhere in the app. Extension distribution is strictly local unpacked mode (`docs/EXTENSION_PERMISSION_AUDIT.md`), and broadening `<all_urls>` host permissions is documented as a mandatory pre-Web-Store hardening item before any public store release. |

---

## Ongoing Safeguards & Pre-Public Sign-Off
1. Any new pricing modal, promotional timer, or analytics script added in the future MUST pass a re-check against all 13 categories above.
2. If analytics or non-essential cookies are introduced later, scripts must stay blocked until explicit Accept/Reject consent is recorded.
3. Legal Counsel / Owner Sign-Off before setting `PRIVATE_MODE=false`:
   - **Reviewed By:** `[TODO: Founder / Legal Advocate Name]`
   - **Review Date:** `[TODO: YYYY-MM-DD]`
   - **Decision:** `[TODO: Approved / Changes Required]`
