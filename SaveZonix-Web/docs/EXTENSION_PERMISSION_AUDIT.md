# Extension Permission & Scope Audit (Phase 7)

Date: `2026-11-28`  
Manifest: `extension/manifest.json` (Manifest V3)

## 1. Current Host & Script Scope Finding
`extension/manifest.json` currently declares:
- `"host_permissions": ["<all_urls>"]`
- Content scripts (`page-shield.js`, `shield.js`, and detector bundle including `content.js`) matching `"<all_urls>"`.
- `service-worker.js` declares `BASE_DYNAMIC_RULES` targeting third-party CDNs (`cdninstagram.com`, adult CDNs, etc.) with `declarativeNetRequest`.

## 2. Safeguards Applied (Phase 7)
1. **Unpacked Local Mode Only:** Removed unrelated third-party Chrome Web Store redirect URLs from frontend and backend configs (`AppConfig.js`, `routes/config.js`, `App.jsx`, `Navbar.jsx`, `EngineTab.jsx`). Extension distribution is strictly documented via local unpacked developer install (`chrome://extensions`).
2. **Third-Party Adapter Flagged Off:** `extension/src/sites/instagram.js` and `extension/src/content/content.js` now gate platform adapters behind `ENABLE_PLATFORM_ADAPTERS: false` by default (`__SAVEZONIX_EXT_FLAGS__`).

## 3. Recommended Pre-Public Hardening (Before Any Store Submission)
- Narrow `"host_permissions"` and `"matches"` from `"<all_urls>"` to explicit YouTube origins (`*://*.youtube.com/*`, `*://*.googlevideo.com/*`) or migrate generic capture to on-demand `activeTab` + `scripting` triggers after explicit user click.
- Remove non-YouTube adult/social `declarativeNetRequest` origin/referer header rules from `service-worker.js` unless scoped via user opt-in host permissions (`chrome.permissions.request`).
- Chrome Web Store Manifest V3 review typically rejects `<all_urls>` unless strictly justified as a core universal feature with explicit prominent disclosure.
