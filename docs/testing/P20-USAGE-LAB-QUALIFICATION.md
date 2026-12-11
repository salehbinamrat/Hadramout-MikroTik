# P20 — isolated usage evidence

**Status: NOT RUN.** P20a and P20b compare supplied counter observations in local tests. They do not establish what any RouterOS field counts, bind an adapter, or qualify device-derived usage. This worksheet defines the read-only evidence needed to review a counter mapping. It does not authorize production access, deployment, or changes to a router or account. It does not accept P15–P19 or authorize quotas or billing.

## Related evidence: scoped active-session counts

[#242](https://github.com/salehbinamrat/Hadramout-MikroTik/pull/242) introduced a read-only aggregate for active HotSpot and PPPoE sessions. [#243](https://github.com/salehbinamrat/Hadramout-MikroTik/pull/243) verified the scoped requests using a synthetic TLS peer: only the count is requested, the PPP result is filtered to PPPoE, and rejected or terminated reads do not produce a confirmed zero. The post-merge [Windows Core](https://github.com/salehbinamrat/Hadramout-MikroTik/actions/runs/48672441759) and [Windows Release](https://github.com/salehbinamrat/Hadramout-MikroTik/actions/runs/48672441864) runs each passed 2,639 tests at commit `9c105e7a5d2004dbd32528f464e14e415025abf2`.

The session count is a point-in-time aggregate, not a byte counter, usage interval, subscriber count or proof of complete accounting. It is not a measurement for User Manager. Physical verification of the scope and filtering remains **NOT RUN**; synthetic evidence does not satisfy P18, P19 or any P20 row below.

## Scope and prerequisites

- Use an independently identified isolated lab device or compatible disposable CHR, an existing read-only access path, and preconfigured synthetic accounts and traffic. No customer records, production access, credential material, or changes to router configuration. If a fixture or authorized read path is unavailable, leave the case NOT RUN. An event requiring an unapproved change stays BLOCKED.
- Qualify each deployed adapter and tested RouterOS build separately: HotSpot, PPPoE, User Manager v6, and User Manager v7. Record the actual package/build, exact application commit, access path, sanitized backend and subject identities, and operator/reviewer. Do not transfer evidence between backends or major versions.
- Use the already approved access procedures for [HotSpot](HOTSPOT-LAB-QUALIFICATION.md), [User Manager v6](UM6-LAB-QUALIFICATION.md), and [User Manager v7](UM7-LAB-QUALIFICATION.md). Follow the [connection qualification](P15-CONNECTION-FIELD-QUALIFICATION.md) where applicable. [Synthetic PPPoE evidence](PPPOE-SYNTHETIC-EVIDENCE.md) is not physical evidence. Do not redirect a loopback-only test tool to a device.
- For each observation record a sanitized read reference and separate authoritative observation of the same counter, exact direction/unit, scope, instant with offset, and evidence of continuity or its absence. Record source/version and proof of the selected read projection. Do not equate the bytes in a traffic fixture with a device counter without checking direction, scope and what it counts.

| Case | Status | Required evidence |
|---|---|---|
| P20-L01 Identity and units | NOT RUN | Map the exact router, service/backend, subject and counter scope. Use asymmetric synthetic traffic to verify both directions and the byte unit against independently read raw values. Identify and explain differences instead of selecting a convenient result. |
| P20-L02 Window and genuine zero | NOT RUN | Compare independently observed start/end readings with the resulting change for the same subject and proven counter lifetime. Separately demonstrate a measured zero window; do not use an absent field or unauthorized read as zero. Record exact instants, not rounded substitutes. |
| P20-L03 Isolation | NOT RUN | Observe two preconfigured synthetic subjects or backends; do not combine counters across scopes, even if visible names coincide. If session and aggregate counters are both present, keep them separate until the evidence shows what each measures. |
| P20-L04 Continuity change | NOT RUN | Use separately observed fixture sessions or approved existing evidence to show how a counter lifetime changes across a session boundary or reset. Reject a cross-boundary comparison even if values rise. No command to force a reset or end a session is authorized. If identity alone cannot establish lifetime, report continuity unverified. |
| P20-L05 Incomplete observation | NOT RUN | Use an approved isolated read fixture to distinguish unavailable, partial or stale evidence from a complete sample. Do not present a partial total when an endpoint or supplied interior sample is untrustworthy. Do not drop a reading or assume continuity to produce a result. |
| P20-L06 Large counter observation | NOT RUN | Compare supported large readings with an independent raw observation using a qualified fixture. If the fixture cannot supply them, keep this case NOT RUN; local 64-bit overflow tests do not prove device behavior. |

For every executed row, record source, expected and observed outcome, timestamps, sanitized evidence reference, and PASS/FAIL/BLOCKED/NOT RUN by backend and build. Investigate discrepancies before accepting an adapter mapping. No adapter is verified by this document; plan/session semantics and production acceptance remain separate.
