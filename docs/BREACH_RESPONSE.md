# Data Breach Response Plan (72-Hour DPDP Protocol)

**Owner / Data Fiduciary:** `[TODO: Business Legal Name]`  
**Incident Lead / Grievance Officer:** `[TODO: Grievance Officer Name]` (`savezonix@gmail.com`)  
**Scope:** SaveZonix Web App (`client/`), API Server (`server/`), MongoDB Database, Cloud Hosting (Vercel/Render), Payment/Email Vendors (Razorpay, Brevo, Gmail SMTP).  
**Last Reviewed:** 2026-11-28  

---

## 1. Roles & Responsibilities
| Role | Responsible Person | Contact |
|---|---|---|
| Incident Commander / Lead | `[TODO: Founder / Lead Engineer Name]` | `[TODO: Phone / Email]` |
| Grievance Officer (DPDP Point of Contact) | `[TODO: Grievance Officer Name]` | `savezonix@gmail.com` |
| Legal / Compliance Advisor | `[TODO: Indian Cyber Law Advocate Name]` | `[TODO: Advocate Contact]` |

---

## 2. 72-Hour Response Timeline

### Hours 0–2: Detection & Initial Triage
1. Confirm whether breach involves personal data (`User` emails/names/hashed passwords, `Payment` order records, `Feedback` emails, `ContactMessage` submissions) or infrastructure secrets (`JWT_SECRET`, `OTP_SECRET`, `MONGO_URI`, `ADMIN_KEY`, `RAZORPAY_KEY_SECRET`, SMTP/Brevo keys).
2. Enable **Maintenance Mode** (`AppConfig.maintenanceMode = true`) or temporarily set `PRIVATE_MODE=true` if active exploitation is ongoing.
3. Preserve raw logs (`Render logs`, `Vercel logs`, `AuditLog` entries, `EmailLog` entries) before wiping or restarting instances.

### Hours 2–12: Containment & Eradication
1. **Force Session Revocation:** Increment `tokenVersion` across affected (or all) `User` records in MongoDB so stolen JWTs fail immediately (`server/middleware/auth.js`).
2. **Rotate Compromised Secrets Immediately** (see `docs/SECRET_ROTATION_CHECKLIST.md`):
   - Rotate `JWT_SECRET`, `OTP_SECRET`, `STREAM_SECRET`, `ADMIN_KEY`.
   - Rotate MongoDB database user credentials and restrict IP Network Access.
   - Rotate Gmail App Password, Brevo API key, Razorpay API/Webhook secrets, and Google OAuth secret.
3. Patch the vulnerability / deploy fix (`full-fix` or hotfix branch).

### Hours 12–48: Impact Assessment & Regulatory Prep
1. Identify affected records (`count`, data categories: names, emails, payment IDs, contact messages).
2. Confirm passwords were `bcryptjs`-hashed (salted) and raw IP addresses/URLs were stripped or HMAC-hashed (`DownloadHistory`/`UsageLog`).
3. Draft regulatory filing for the **Data Protection Board of India** (DPDP Act, 2023 Section 8(6) & Rules).

### Within 72 Hours: Formal Notifications
1. Submit formal breach intimation to the **Data Protection Board of India** (and CERT-In within 6 hours where applicable under CERT-In 2022 Directions for cyber incidents).
2. Notify affected users directly via email (`savezonix@gmail.com` / Brevo verified sender) without undue delay.
3. Document remediation actions and update `AuditLog` / post-mortem record.

---

## 3. Data Protection Board of India Notification Template
```text
To: Data Protection Board of India
Subject: Personal Data Breach Intimation under DPDP Act — [TODO: Business Legal Name] (SaveZonix)

1. Data Fiduciary Details:
   - Entity Name: [TODO: Business Legal Name]
   - Website / Platform: https://savezonix-pro.vercel.app/
   - Grievance Officer: [TODO: Grievance Officer Name] | Email: savezonix@gmail.com | Address: [TODO: Registered Indian Address]

2. Nature & Timing of Breach:
   - Detected On: [YYYY-MM-DD HH:MM IST]
   - Estimated Occurrence Window: [Start - End]
   - Category of Incident: [Unauthorized Access / Credential Exposure / Vendor Incident / Other]

3. Scope & Affected Personal Data:
   - Approximate Affected Users: [Number]
   - Data Categories Involved: [e.g., Names, Emails — Note: passwords stored as salted bcryptjs hashes; download URLs not logged]

4. Immediate Containment & Mitigation Taken:
   - Revoked active user sessions (tokenVersion increment)
   - Rotated API keys, JWT/OTP secrets, DB credentials
   - Applied security patch: [Commit / PR reference]

5. User Notification Status:
   - Affected users notified via email on [Date/Time].
```

---

## 4. Affected User Notification Email Template
```text
Subject: Important Security Notice Regarding Your SaveZonix Account

Hello [User Name],

We are writing to inform you about a security incident detected on [Date] affecting [describe scope clearly, e.g., user profile email/name records].

What happened:
[Brief factual description in plain language.]

What data was involved:
- [List exact fields, e.g., Email address, Name]
- [Clarify what was NOT exposed, e.g., Raw passwords (salted bcryptjs hashed), UPI/Card numbers (processed via Razorpay), raw browsing/download URLs]

What we have done:
1. Contained the unauthorized access and patched the root cause.
2. Invalidated all active sessions and rotated server encryption keys.

What you should do:
- Log in and reset your password using "Forgot Password".
- If you reused your password elsewhere, change it on those services as well.
- Beware of suspicious emails asking for OTPs or payments.

Contact / Grievance Officer:
Name: [TODO: Grievance Officer Name]
Email: savezonix@gmail.com
Address: [TODO: Registered Indian Address]

Sincerely,
[TODO: Business Legal Name] (SaveZonix)
```
