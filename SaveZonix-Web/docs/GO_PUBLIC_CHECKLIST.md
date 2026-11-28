# Go-Public Checklist (Before Switching `PRIVATE_MODE=false` or `ALLOW_LIVE_PAYMENTS=true`)

Yeh checklist follow kiye bina **kabhi bhi** `PRIVATE_MODE=false` aur `ALLOW_LIVE_PAYMENTS=true` enable na karein.

---

## 1. Business Registration & Tax Compliance
- [ ] Business legal entity name confirm aur site footer/legal pages par update karein (`[TODO: Legal Entity Name]`).
- [ ] Business type (`Proprietorship` / `LLP` / `Private Limited`) verify karein.
- [ ] GST registration check karein: agar applicable ho to valid GSTIN Footer/Invoices par add karein; nahi to `"GST unregistered (below threshold)"` threshold compliance confirm karein.
- [ ] Registered Indian physical address aur active customer support phone number update karein.

## 2. Payment Gateway & Financial Readiness (Razorpay)
- [ ] Razorpay Merchant KYC 100% approve karwayein (Website compliance review including Privacy, Terms, Refund, Contact details).
- [ ] Test Mode (`rzp_test_*`) par poora end-to-end payment + webhook flow verify karein.
- [ ] Live keys (`rzp_live_*`) aur live `RAZORPAY_WEBHOOK_SECRET` sirf Render / server environment mein set karein — kabhi frontend ya git mein nahi.
- [ ] `ALLOW_LIVE_PAYMENTS=true` tabhi set karein jab upar aur neeche ke sabhi steps verify ho jayein.

## 3. Mandatory Consumer & Legal Policies
- [ ] **Refund & Cancellation Policy:** Exact refund window (`[TODO: Refund window days]`), processing timeline, non-refundable cases, aur double-charge resolution site par publish karein (`/refund`).
- [ ] **Privacy Policy (`18+` & DPDP Compliance):** Data collection, hashed IPs, retention table (exact days), third-party vendors, user rights (export, edit, delete, withdraw consent), aur 72-hour breach protocol publish karein.
- [ ] **Terms of Service:** Indian governing law, permitted-content usage rule, one-time (no auto-renew) billing explanation, aur 12-month reasonable liability cap update karein.
- [ ] **Seller Details Footer & Contact Page:** Legal Name, Registered Address, Phone, GST status, Support Email, aur **Grievance Officer Name + Email + Address** dikhna chahiye.

## 4. Grievance Officer & Support Operations
- [ ] Named Grievance Officer assign karein (`[TODO: Grievance Officer Name]`).
- [ ] Contact form (`POST /api/contact`) live email delivery (SMTP / Brevo) verify karein.
- [ ] 48-hour acknowledgement aur 30-day resolution SLA follow karne ka process ready rakhein.

## 5. Consent, Age Gate & Cookie Compliance
- [ ] Signup aur Checkout dono par **unchecked** `18+ & Terms/Privacy` required consent checkbox live verify karein.
- [ ] Optional **unchecked** marketing consent checkbox verify karein.
- [ ] Agar analytics/GA4 future mein add karein to Accept/Reject Cookie Consent banner ke bina scripts load na hone dein.

## 6. Dark Pattern & Platform Honesty Audit
- [ ] `docs/DARK_PATTERN_SELF_AUDIT.md` ke 13 CCPA points dubara check aur sign-off karein.
- [ ] Ensure karein koi fake ratings, fake reviews, fake urgency timers, pre-selected annual upsells, ya unimplemented platform claims website par na hon.

## 7. Security, Indexing & SEO Cutover
- [ ] Sabhi secrets (`JWT_SECRET`, `ADMIN_KEY`, `OTP_SECRET`, `SMTP_PASS`, `BREVO_API_KEY`, `RAZORPAY_KEY_SECRET`, Admin password) rotate karein (`docs/SECRET_ROTATION_CHECKLIST.md`).
- [ ] `PRIVATE_MODE=false` set karne ke saath-saath:
  - `client/public/robots.txt` ko `Allow: /` (sirf `/admin`, `/api/` disallow) par update karein.
  - `vercel.json` aur `client/vercel.json` (root + `SaveZonix-Web/`) se `X-Robots-Tag: noindex, nofollow` header hata kar redeploy karein.

## 8. Professional Advocate (Vakeel) Review
- [ ] Live public launch aur real user payments shuru karne se pehle kisi **Indian Cyber / IT & Consumer Law Advocate** se Privacy Policy, Terms of Service, Refund Policy, aur Copyright/YouTube licensing risks ka final legal review karwayein.
