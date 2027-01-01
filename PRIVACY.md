# Privacy Policy

DeskSpace (Windows desktop app + Chromium MV3 companion extension) is **100% local-first** and collects **zero telemetry, zero analytics, and zero cloud-synced personal data**.

## What Data Is Stored Locally

All data stays strictly on your own Windows device under `%LOCALAPPDATA%\DeskShelf\`:

- **Layout & themes (`board.json`):** Your desktop tiles, folder groupings, monitor layouts, and theme settings.
- **Optional context database (`deskspace\deskspace.db`):** Encrypted locally with SQLite3MC + Windows DPAPI. Stores scrubbed URL/window metadata, titles/anchors, workflow transition edges, episode summaries, IA override rules, Focus Shield rules, and compact online-learning weights (`model_state`).
- **Browser extension local storage (`chrome.storage.local`):** Theme cache, New Tab shortcut layout, recent local proposals, Focus Shield blocklist/pause state, and synced IA rule cache.
- **Diagnostic log (`deskshelf.log`):** Rotated at 500 KB and scrubbed through `SecretScrubber` before writing.

## What Data Is Sent Off-Device

**None.** DeskSpace has no backend servers, no accounts, no remote analytics, and no remote LLM inference. The browser extension communicates exclusively with the local `com.deskspace.host` Native Messaging relay on your own machine.

*(The optional Weather and Agenda desktop widgets only fetch the city forecast or iCal `.ics` link you explicitly configure.)*

## Secret & PII Redaction

Before any snapshot, title, URL, handoff export, or log line is persisted, DeskSpace's deterministic local scrubber strips common API tokens (AWS, GitHub, GitLab, Hugging Face, OpenAI, Anthropic, Stripe, Slack, Google), PEM private keys, JWTs, auth headers, sensitive URL parameters, emails, SSNs, and payment card patterns.

## User Controls: Pause & Cryptographic Wipe

- **Pause (`PAUSE` in DeskSpace Control):** Immediately halts new local writes, clears transient repo/branch state, and stops outbound browser `tab_event` messages.
- **Delete single entry:** Removes the entity and its FTS5 index entries immediately and suppresses re-enqueueing.
- **Wipe (`WIPE` in DeskSpace Control):** Securely overwrites and deletes the encrypted database, WAL/SHM files, and DPAPI-wrapped key, rotates `db_instance_id`, and signals the browser extension to clear its local IA, proposals, and Focus caches.
- **Uninstall:** Removes installed executables, HKCU Native Messaging registrations, and taskbar pins cleanly while preserving your layout unless wiped.
