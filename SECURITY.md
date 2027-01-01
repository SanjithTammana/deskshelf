# Security Policy

## Supported Versions

| Version | Supported |
|---|---|
| `3.0.x` (`deskspace-v3`) | Yes |
| `< 3.0.0` | Upgrade to `3.0.x` |

## Reporting a Vulnerability

Please report security issues privately via GitHub Security Advisories (**Security → Advisories → Report a vulnerability**) instead of opening a public issue. Include reproduction steps, affected component (desktop app, NativeAOT host, or browser extension), and impact.

## Security Architecture & Threat-Model Boundaries

DeskSpace is built around strict local-only isolation:

- **Storage at rest:** Local context database uses encrypted SQLite3MC (`PRAGMA journal_mode = WAL`, `temp_store = MEMORY`, `auto_vacuum = INCREMENTAL`) with a random 256-bit DEK wrapped by Windows DPAPI (`CurrentUser`) and restricted file ACLs.
- **Secret & PII scrubbing:** A 4-stage deterministic `SecretScrubber` redacts API keys, tokens, PEM blocks, JWTs, emails, SSNs, card numbers, and sensitive URL query parameters **before** truncation, storage, FTS indexing, handoff export, or diagnostic logging.
- **IPC hardening:** Communication between Chromium and `DeskShelf.exe` flows through the standalone NativeAOT `DeskSpaceHost.exe` relay over a per-user Named Pipe (`DeskSpace.IPC.<SID>.v1`) with:
  - `FILE_FLAG_FIRST_PIPE_INSTANCE` (anti-squatting)
  - `PIPE_REJECT_REMOTE_CLIENTS` (no SMB/network access)
  - Explicit DACL granting the current user SID only (never `Everyone` or `AllApplicationPackages`)
  - Mandatory Integrity Control `S:(ML;;NRNW;;;ME)` blocking Low-Integrity processes from reading or writing
  - Held-handle peer verification checking `TokenIntegrityLevel >= Medium` and canonical executable path
  - `256 KiB` pre-allocation frame cap on inbound requests
- **Browser extension least privilege:** Zero `content_scripts`, zero `web_accessible_resources`, and zero unconditional `host_permissions`. Focus Shield uses DNR `block` rules plus `tabs.onUpdated` redirect to avoid extension fingerprinting. Safe return URLs enforce strict same-domain HTTP(S) validation.
- **Supply chain:** Release workflows run NuGet vulnerability audits, emit JSON SBOMs, generate `SHA256SUMS.txt`, and attest SLSA build provenance (`actions/attest-build-provenance`).

### Explicit Non-Goals / Residual Boundaries

- **Active same-user malware:** DPAPI protects against offline disk theft, multi-user snooping, and accidental backup leaks. It does **not** protect against malicious code already executing under the same logged-in Windows user account (standard Windows security boundary).
- **Authenticode signing:** Releases are unsigned until a public signing certificate is configured (`SIGN_CERT_PFX`). Users should verify `SHA256SUMS.txt` and build-provenance attestations.
