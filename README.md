# SaveZonix

Windows desktop media downloader built with **.NET 10** (`SaveZonix-App`), accompanied by an unpacked **Manifest V3 Chromium Extension**, a **React + Vite web portal** (`SaveZonix-Web/client`), and an **Express / MongoDB cloud API** (`SaveZonix-Web/server`) for user accounts, subscriptions, and analytics.

---

## Deployments

| Component | Host | URL |
| :--- | :--- | :--- |
| **Web Portal** | Vercel | [https://savezonix-pro.vercel.app](https://savezonix-pro.vercel.app) |
| **Admin Dashboard** | Vercel | [https://savezonix-pro.vercel.app/admin/overview](https://savezonix-pro.vercel.app/admin/overview) |
| **Backend API** | Render | [https://savezonix.onrender.com](https://savezonix.onrender.com) |
| **Desktop App Local UI** | Kestrel (Win x64) | `http://localhost:50550` |
| **Desktop Installer** | Windows x64 | Built via Inno Setup (`build-installer.bat`) |

---

## Architecture

```mermaid
flowchart TD
    Browser[Chromium Browser] --> Ext[Companion Extension MV3]
    Ext -->|Send URL or Queue| App[Desktop App - .NET 10 :50550]
    Ext -.->|Native Host| Host[SaveZonixHost]

    subgraph "Local Desktop Client"
        App --> SQLite[(SQLite savezonix.db)]
        App --> Engine[256-Thread Parallel Downloader]
        App --> Mux[Bundled FFmpeg / FFprobe]
        App --> Player[Embedded Cinema Player]
    end

    subgraph "Cloud Web Stack"
        App -->|Auth / Telemetry| API[Express API - SaveZonix-Web/server]
        Web[React Portal - SaveZonix-Web/client] --> API
        API --> MongoDB[(MongoDB Atlas - saveZonix)]
        API --> Email[Gmail SMTP / Brevo API]
    end
```

---

## Repository Structure

```text
SaveZonix/
├── .github/workflows/release.yml    # GitHub Actions desktop/web release workflow
├── .gitignore
├── build-installer.bat              # Builds app, bundles extension ZIP & compiles Inno Setup EXE
├── sync-logo.bat                    # Syncs brand logo assets across desktop, web & extension
├── branding/                        # Shared logo.png & sync-branding.ps1
├── README.md
│
├── SaveZonix-App/                   # Desktop app (.NET 10 ASP.NET Core / Win-x64)
│   ├── Program.cs / Zonix.csproj    # ASP.NET Core host entry & project file
│   ├── Controllers/                 # MVC controllers (Home, Account, Cinema, Playlist, Admin, Legal)
│   ├── Core/                        # ParallelDownloader, YouTubeClientFactory, MediaValidator, MediaHelper, Engines/, Extractors/
│   ├── Data/                        # SaveZonixDbContext (SQLite savezonix.db + QualityUpgradeCache)
│   ├── Endpoints/                   # Minimal API slices (Auth, Download, Extension, MediaPower, System)
│   ├── Extension/                   # Unpacked Chromium Extension (Manifest V3)
│   ├── Extensions/                  # DI registration & security middleware extensions
│   ├── Hubs/                        # SignalR download progress hub
│   ├── Models/                      # Domain, playlist & API request/response models
│   ├── Services/                    # YouTubePlaylistService, PlaylistQueueManager, MongoDbAnalyticsService, Redis, Email & SQLite history
│   ├── ViewComponents/ & ViewModels/# MVC view components & view models
│   ├── Views/                       # Razor views (Home, Playlist Studio, Downloads, Admin, Account, Cinema, Legal)
│   ├── wwwroot/                     # Desktop frontend scripts, CSS & synced SaveZonix-Extension.zip
│   ├── deploy/                      # Dockerfile, docker-compose.yml & render.yaml
│   ├── scripts/                     # Setup/utility batch & PowerShell scripts (setup-ffmpeg, build_installer)
│   └── installer/                   # Inno Setup configuration (installer.iss)
│
├── SaveZonixHost/                   # Windows native messaging host launcher
├── SaveZonix.Tests/                 # xUnit unit & integration test suite (.NET 10)
│
└── SaveZonix-Web/                   # Hosted web portal, Electron wrapper & API
    ├── client/                      # React + Vite frontend (includes synced public/SaveZonix-Extension.zip)
    ├── desktop/                     # Electron desktop wrapper, afterPack hook & icons
    ├── docs/                        # Security, extension audit & release checklists
    ├── scripts/                     # Extension packaging, EXE builder & PII cleanup scripts
    ├── .env.example                 # Shared root environment template
    ├── package.json                 # Workspace & dev scripts (concurrently server + client)
    └── server/                      # Node.js + Express backend (saveZonix MongoDB DB)
        ├── config/                  # Environment validation & policy config
        ├── controllers/             # Download & playlist controllers
        ├── middleware/              # JWT auth, quotas, rate limiters & security headers
        ├── models/                  # Mongoose models (User, Plan, Payment, Coupon, AuditLog, UsageLog, etc.)
        ├── prisma/                  # Prisma schema definitions
        ├── routes/                  # API routes (auth, downloads, playlist, plans, payment, admin, feedback, contact)
        ├── seeds/                   # Database & default plan seeders (sole admin via seedDatabase.js)
        ├── services/                # MediaResolver, FFmpegService, DownloadManager, TurboDownloader, ContentPolicy
        ├── utils/                   # Signed stream URLs, SSRF guard, ResilientCache, cloud auth bridge
        ├── server.js                # Express + Socket.IO entrypoint
        ├── .env.example             # Backend environment template
        └── test_*.js                # Security controls, plan/limit & logging verification suites
```

---

## Key Features

### Desktop App (`SaveZonix-App` v2.5.4)
- **Max-Bitrate 4K/8K & Lossless Remuxing:** Prioritizes resolution height and bitrate so high-bitrate `VP9` 4K/8K streams beat lower-bitrate `AV1`, remuxing cleanly via `FFmpeg -c:v copy` (pairing native AAC or `256k` AAC audio transcoding when needed).
- **Multi-Language Closed Captions (CC):** Extracts YouTube caption manifests via `YoutubeExplode`, embeds soft `.srt` subtitle tracks (`-c:s mov_text`) with ISO 639-2 language metadata (`eng`, `hin`, etc.), and supports saving external `.srt` files alongside downloads.
- **Official Higher-Quality Track Upgrade (`144p`–`1080p` → Highest Available):** Same-channel verified lookup (`±5s` duration, variant/similarity guardrails, 7-day SQLite `QualityUpgradeCache`, max-2 worker jittered rate limiting) to upgrade low-resolution tracks to official `1080p` / `2K` / `4K` / `8K` uploads.
- **Progressive Disclosure Playlist Studio:** Clean 2-tier toolbar with **Quality**, **Find Higher Quality (Official 1080p / 4K / 8K)**, **Download Selected**, and a collapsible **⚙ Advanced Settings** panel (`Format`, `Parallel Downloads` 1–10 streams, `Subtitles / CC`, naming/keep-`.srt` checkboxes, `Download All`) persisted in `localStorage`.
- **Parallel Chunk Downloader & HLS Capture:** Dynamic thread scaling (up to 256 workers), real `.m3u8` capture, strict MP4/media validation, and accurate probed resolution/codec metadata persisted in SQLite (`savezonix.db`).
- **Admin Dashboard & Cinema Player:** Role-gated local `/Admin` settings dashboard, real-time `/Account/Downloads` queue & playlist progress tracking, and embedded Cinema player.

### Web Portal & API (`SaveZonix-Web`)
- **Stream Resolution & Quota Enforcement:** YouTube Web Utility (`MediaResolver` normalized `2K`/`4K` bitrate-sorted stream matching, `FFmpegService` live muxing), plan-based daily/quality enforcement, and Render + Vercel deployment support.
- **Auth & OTP Security:** Dual-channel Gmail SMTP + Brevo REST API failover, HMAC-SHA256 OTP hashing with TTL cleanup, magic-link verification, SSRF guards, and signed stream tokens.
- **Unpacked Companion Extension Sync:** Built from `SaveZonix-App/Extension` into both `SaveZonix-App/wwwroot/SaveZonix-Extension.zip` and `SaveZonix-Web/client/public/SaveZonix-Extension.zip`.

---

## Getting Started & Commands

### Prerequisites
- Windows 10/11 (64-bit)
- [.NET 10.0 SDK](https://dotnet.microsoft.com/download)
- [Node.js 18+](https://nodejs.org/)
- MongoDB (Atlas or local instance for cloud auth/telemetry)
- [Inno Setup 6](https://jrsoftware.org/isdl.php) (optional, for building the Setup EXE)

### 1. Run Desktop App
```powershell
cd SaveZonix-App
dotnet restore
dotnet run
```
Starts locally at `http://localhost:50550`.

### 2. Run .NET Tests
```powershell
dotnet test SaveZonix.Tests/SaveZonix.Tests.csproj --verbosity normal
```

### 3. Configure & Run Web Frontend & Backend (`SaveZonix-Web`)
Copy `SaveZonix-Web/server/.env.example` to `SaveZonix-Web/server/.env` (set `MONGO_URI` to the `saveZonix` database, `JWT_SECRET`, `OTP_SECRET`, `STREAM_SECRET`, `ADMIN_KEY`, and `CLIENT_URL`).

```powershell
# Backend API (http://localhost:5001)
npm --prefix SaveZonix-Web/server install
npm --prefix SaveZonix-Web/server run seed    # Seeds plans & sole admin (zaidm1323@gmail.com)
npm --prefix SaveZonix-Web/server start

# Server verification suite
npm --prefix SaveZonix-Web/server test

# Frontend client (http://localhost:5173) and production build
npm --prefix SaveZonix-Web/client install
npm --prefix SaveZonix-Web/client run dev
npm --prefix SaveZonix-Web/client run build
```

> **Admin Account Governance:** Only the single admin account (`zaidm1323@gmail.com`) is seeded inside `SaveZonix-Web/server/seeds/seedDatabase.js`; no admin password is stored in `.env`.

### 4. Build Windows Setup Installer
```cmd
build-installer.bat
```
Builds `SaveZonix-App` (`win-x64`), `SaveZonixHost`, repacks `SaveZonix-Extension.zip`, and outputs `SaveZonix-App\installer\SaveZonix-Setup-v2.5.4.exe`.

---

## API Reference (Highlights)

### Cloud API (`SaveZonix-Web/server`)
| Method | Endpoint | Description | Auth |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/auth/send-register-otp` | Sends registration OTP & magic link | Public |
| `POST` | `/api/auth/verify-register-otp` | Verifies registration OTP and creates user | Public |
| `POST` | `/api/auth/magic-verify` | Handles 1-click email magic link verification | Public |
| `POST` | `/api/auth/send-reset-otp` | Sends password reset OTP | Public |
| `POST` | `/api/auth/verify-reset-otp` | Verifies reset OTP and updates password | Public |
| `POST` | `/api/auth/login` | Email/password login, returns JWT | Public |
| `GET` | `/api/auth/me` | Current user profile | Bearer Token |
| `POST` | `/api/downloads/resolve` | Resolves video metadata & stream options | Public |
| `GET/POST` | `/api/downloads/stream` | Prepares / streams media via signed URL | Quota Checked |
| `GET` | `/api/app-config` | Client configuration for desktop & web | Public |
| `GET` | `/api/admin/stats` | System metrics and telemetry | Admin |

### Local Desktop API (`SaveZonix-App`)
| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `POST` | `/api/analyze` | Extracts streams and closed caption tracks for a URL |
| `POST` | `/api/download` | Starts single download (supports CC embedding & official upgrade) |
| `POST` | `/api/playlist/load` | Loads playlist items and metadata |
| `POST` | `/api/playlist/probe` | Probes real available stream resolutions per video |
| `POST` | `/api/playlist/upgrade-4k` | Scans low-res tracks (`144p`–`1080p`) for official higher-res uploads |
| `POST` | `/api/playlist/download-batch` | Queues batch playlist download |
| `GET` | `/api/playlist/status/{jobId}` | Current progress of active playlist batch job |
| `POST` | `/api/playlist/cancel/{jobId}` | Cancels active batch job |
| `GET` | `/api/downloads/active-all` | Returns all active single & playlist downloads |
| `GET` | `/api/system/health` | Health check and engine version |

---

## Changelog Highlights

### v2.5.4 (Current)
- **Playlist Studio Progressive Disclosure & `.sz-control-select`:** Decluttered toolbar into a minimal 2-tier Primary + collapsible `⚙ Advanced Settings` panel (`localStorage` persisted), unified `<select>` styling with `appearance: none` and clean Flexbox/Grid layout.
- **All-Resolution Official Quality Upgrade:** Extended official same-channel upgrade lookup to support `144p`–`1080p` tracks upgrading to verified `1080p` / `2K` / `4K` / `8K` versions, backed by 7-day SQLite `QualityUpgradeCache` and `All Checked (N Upgraded)` scan tracking.
- **Max-Bitrate 4K/8K & Soft CC Embedding:** Prioritized bitrate descending (`VP9` over lower-bitrate `AV1`), lossless `-c:v copy` MP4 muxing, and multi-language `-c:s mov_text` closed caption embedding.
- **Web Portal & Extension Sync (`SaveZonix-Web`):** Fixed frosted sticky header/scroll offsets, dashboard plan skeleton, `/playlist-downloader` default tab, `MediaResolver` `4K`/`2K` bitrate selection, playlist title sanitization, and synced `SaveZonix-Extension.zip`.

---

## License

Proprietary. All rights reserved.  
Copyright (c) 2026 SaveZonix Inc.
