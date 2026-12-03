# Master plan v1.0 — 2026-11-26
Do not mark steps complete until evidence exists.

| Phase | Steps | Exit gate |
|---|---|---|
| 1 | P01 reference audit; P02 requirements; P03 SDK/architecture; P04 source baseline; P05 CI | Both checks, four packages, physical target evidence |
| 2 | P06 boundaries; P07 SQLite; P08 transactions/migrations; P09 credentials; P10 audit/backups | Crash, migration, restore tests |
| 3 | P11 library comparison; P12 TLS transport; P13 capability detection; P14 reconnect/cancel; P15 v6/v7 lab | Live operation and interruption tests |
| 4 | P16 UM v6; P17 UM v7; P18 Hotspot; P19 PPPoE; P20 plans/usage/sessions | Correct adapter and actual data |
| 5 | P21 secure generation; P22 uniqueness; P23 batches; P24 reconciliation/resume; P25 archive | 100–10000 batches, no duplicate/lost confirmed vouchers |
| 6 | P26 model; P27 designer; P28 templates/QR; P29 thermal/paper; P30 export | Real printer and RTL fidelity |
| 7 | P31 sales; P32 distributors; P33 POS; P34 accounts; P35 reports | Transaction integrity |
| 8 | P36 multi-router; P37 metrics; P38 discovery; P39 topology; P40 diagnostics/change guard | Bounded polling; safe changes |
| 9 | P41 design; P42 RTL/accessibility; P43 permissions; P44 optional RADIUS; P45 security | Role isolation and offline operation |
| 10 | P46 cleanup; P47 performance; P48 real RouterOS; P49 install/upgrade/restore; P50 release | Full evidence and sign-off |

Every PR: inspect, write regression tests, implement, review, run Windows Core and Windows Release in parallel. Release tests precede packaging. No merge unless both succeed on exact head. Never bypass failures; diagnose root cause. Four packages with SHA256. No live production router changes without approval. No secrets in Git. No runtime web stack or empty placeholder projects.

## Development checkpoint — P18a
P17b.6c.8 passed hosted CI; actual UM6/UM7 activation and P15/P17 field gates remain open (see qualification records). Do not treat the synthetic reviews, signatures or local preparation as live activation permission. Begin independent read-only P18 work on the existing transport while the isolated UM field environment is unavailable, as with earlier independent P17 reads. This sequencing does not waive any exit gate. No production release or mutation until the applicable field evidence is accepted. P18a: local Hotspot user/profile exact reads; subsequent P18 work must qualify active sessions, effective scope and safe mutation in an isolated lab before operational use. P19 and later phases remain pending.

### P18b — Local Hotspot session and policy observation
Read /ip/hotspot/active/print by exact user name (maximum 128 rows), with fixed nonsecret projection: opaque session ID, user, server, domain, login method and raw uptime/session-time-left/idle-time. Reject wrong identity, missing server, duplicate opaque IDs case-insensitively, incomplete/rejected replies and overflow of row bound; return empty only on completed empty read. No address/MAC or credential projection. Local account review reads the account and referenced profile, observes matching active sessions once, then rereads the profile and account on the same authenticated session and deadline. Compare exact account identity, disabled state, server, profile and raw configured limits and profile fields; allow volatile counters/time to change and return later user counters. Reject absent/invalid referenced profile and unknown disabled state; an absent local account is not proof of absent remote/RADIUS sessions. Keep sessions strictly as name matches (possibly RADIUS/trial) rather than attributing them to local authentication, deriving effective policy, expiry, or merging session usage. Repeated reads are not an atomic router snapshot. Existing enrolled TLS wrapper and bounded read-only reconnect apply; no automatic write, disconnect, entitlement decision or production authorization. Reference: https://help.mikrotik.com/docs/spaces/ROS/pages/56459266/HotSpot%2B-%2BCaptive%2Bportal . Nineteen synthetic TLS cases; hosted CI pending, actual RouterOS field qualification NOT RUN. Next P18: qualify local scope and actual session semantics, then design safe operations with durable identity and explicit approval. Previous UM field gates remain open.
