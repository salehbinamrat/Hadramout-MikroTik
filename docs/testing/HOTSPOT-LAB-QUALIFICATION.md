# HotSpot P18 — isolated RouterOS and VPN qualification

Status: NOT RUN. This checklist records evidence for P18; it is not authorization to alter a router. The synthetic TLS and SQLite checks in P18c.11 do not establish real RouterOS behavior. The managed qualification transport is restricted to literal IPv4 loopback. Do not bypass that restriction with a relay, tunnel or altered identity configuration.

## Basis

- [Approved P18 roadmap](../roadmap/MASTER-PLAN.md), especially P18b and P18c.10d–11e.
- [RouterOS API](https://manual.mikrotik.com/docs/developer-guides/api/) and [RouterOS HotSpot](https://manual.mikrotik.com/docs/authentication-authorization-accounting/hotspot-captive-portal/); check behavior against the lab's exact version rather than inferring v6 behavior from v7.
- [UM6 qualification](UM6-LAB-QUALIFICATION.md) and [UM7 qualification](UM7-LAB-QUALIFICATION.md) inform evidence format only; they cannot establish HotSpot behavior.
- CI baseline: merge 807e4b1abbf7497883a47970108549750fc7a865; Windows Core 47215220119 and Windows Release 47215220062 passed. Physical results remain NOT RUN.

## Preconditions

Use a dedicated, isolated RouterOS lab or compatible disposable CHR only. No production routers, subscribers, live RADIUS, shared credentials or public API exposure. Use synthetic records and an independently verified certificate and target identity. Record exact package SHA-256, application commit, RouterOS build and architecture, lab revision, access type (LAN or already established lab VPN), UTC time, tester and reviewer. Do not retain raw credentials, keys, customer information or production addresses.

Start with read-only validation through the supported read path. Stop if isolation, target identity, certificate verification or permitted visibility cannot be demonstrated. Never disable identity checks to force a test to run.

| Case | Status | Required observation |
|---|---|---|
| HMK-P18-L01 | NOT RUN | Over LAN, observe and record the intended lab router identity and authenticated read. Document incomplete visibility as such. |
| HMK-P18-L02 | NOT RUN | Repeat over an independently established lab VPN. Confirm the same intended identity; reachability alone is not sufficient. |
| HMK-P18-L03 | NOT RUN | Compare a synthetic HotSpot account, profile and session with an independent observation of RouterOS. Distinguish a completed empty read from unavailable or incomplete evidence. |
| HMK-P18-L04 | NOT RUN | During a controlled interruption of the isolated lab route, observe how the supported read path reports uncertainty. Do not switch target, infer absence, or resend a mutation. |
| HMK-P18-L05 | BLOCKED | Actual disabled creation, interrupted receipt, and independent readback require a separate approved isolated procedure and verified authorization. Do not run them using the synthetic-only entry point. |

Report expected and actual result, PASS/FAIL/NOT RUN/BLOCKED, and a sanitized evidence reference for each case. Qualify each supported RouterOS build and path explicitly. A missing report is not a pass. Do not mark P18 complete, start P19, or use this checklist as authority to mutate or activate an account on a real system.

## Pre-field read interruption check

The first P18 field-evidence checklist (#112) landed at c695338a7fb0502f6f0134222b4641f553545e96; main Windows Core 47219091446 and Release 47219091497 passed. Before the L03/L04 field run, exercise two pinned loopback cases using the same HotSpot read code: a peer closes before any account result or final completion, and a peer closes after one valid session row without final completion. Both must return a transport error and invalidate that session; neither may be represented as missing account or complete session data. Compare against the retained completed-empty query and successful review cases. This is automated pre-field evidence only. L01–L04 remain NOT RUN on actual RouterOS, and L05 remains BLOCKED.
