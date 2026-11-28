# Go-Public Checklist (Before Switching `PRIVATE_MODE=false` or `ALLOW_LIVE_PAYMENTS=true`)

Never enable `PRIVATE_MODE=false` or `ALLOW_LIVE_PAYMENTS=true` without completing every verification step in this checklist.

---

## 1. Business Registration & Tax Compliance
- [ ] Confirm the legal business entity name and update the site footer and legal pages (`[TODO: Business Legal Name]`).
- [ ] Verify the business entity type (`Proprietorship` / `LLP` / `Private Limited`).
- [ ] Check GST registration status: if applicable, add a valid GSTIN to the Footer and invoices; otherwise confirm `"Not GST registered (below threshold)"` compliance.
- [ ] Update the registered Indian physical address and active customer support phone number.

## 2. Payment Gateway & Financial Readiness (Razorpay)
- [ ] Complete 100% Razorpay Merchant KYC approval (including website compliance review for Privacy, Terms, Refund, and Contact pages).
- [ ] Verify the full end-to-end payment + webhook flow in Test Mode (`rzp_test_*`).
- [ ] Configure Live keys (`rzp_live_*`) and Live `RAZORPAY_WEBHOOK_SECRET` strictly in the Render / server environment — never in frontend code or git.
- [ ] Only set `ALLOW_LIVE_PAYMENTS=true` once all preceding and following checks are verified.

## 3. Mandatory Consumer & Legal Policies
- [ ] **Refund & Cancellation Policy:** Publish exact refund window (`[TODO: Refund window (days)]`), processing timeline, non-refundable cases, and duplicate-charge resolution at `/refund`.
- [ ] **Privacy Policy (`18+` & DPDP Compliance):** Publish exact data collection details, hashed IPs, retention schedule (exact days), third-party processors, user rights (export, edit, delete, consent withdrawal), and 72-hour breach protocol.
- [ ] **Terms of Service:** Update Indian governing law, permitted-content usage rules, one-time (no auto-renewal) billing disclosure, and 12-month aggregate liability cap.
- [ ] **Seller Details Footer & Contact Page:** Display Legal Name, Registered Address, Phone, GST status, Support Email, and **Grievance Officer Name + Email + Address**.

## 4. Grievance Officer & Support Operations
- [ ] Designate a named Grievance Officer (`[TODO: Grievance Officer Name]`).
- [ ] Verify live email delivery for the contact form (`POST /api/contact`) via SMTP / Brevo.
- [ ] Establish internal workflow to meet the 48-hour acknowledgement and 30-day resolution SLA.

## 5. Consent, Age Gate & Cookie Compliance
- [ ] Verify that required **unchecked** `18+ & Terms/Privacy` checkboxes appear on both Signup and Checkout flows.
- [ ] Verify that optional marketing consent checkboxes remain **unchecked** by default.
- [ ] If analytics/GA4 is added in the future, ensure scripts never load before obtaining explicit Accept/Reject Cookie Consent banner confirmation.

## 6. Dark Pattern & Platform Honesty Audit
- [ ] Re-verify and sign off against India's CCPA Dark Patterns guidelines (ensure zero false urgency/scarcity, zero basket sneaking, zero subscription traps).
- [ ] Confirm no fake ratings, fake reviews, fake countdown timers, pre-selected annual upsells, or unsupported platform claims exist anywhere on the site.

## 7. Security, Indexing & SEO Cutover
- [ ] Rotate all production secrets (`JWT_SECRET`, `ADMIN_KEY`, `OTP_SECRET`, `SMTP_PASS`, `BREVO_API_KEY`, `RAZORPAY_KEY_SECRET`, Admin password) before public launch.
- [ ] Alongside setting `PRIVATE_MODE=false`:
  - Update `client/public/robots.txt` to `Allow: /` (disallowing `/admin` and `/api/`).
  - Remove `X-Robots-Tag: noindex, nofollow` headers from `vercel.json` and `client/vercel.json` (root + `SaveZonix-Web/`) and redeploy.

## 8. Professional Advocate (Legal Counsel) Review
- [ ] Before opening public access or accepting live user payments, obtain final legal review of the Privacy Policy, Terms of Service, Refund Policy, and Copyright/YouTube licensing risk from an **Indian Cyber / IT & Consumer Law Advocate**.
