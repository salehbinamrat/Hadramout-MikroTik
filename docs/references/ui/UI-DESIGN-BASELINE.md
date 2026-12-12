# Hadramout MikroTik — mandatory primary visual design reference v1.1 (2026-12-12)

## Owner approval — 2026-12-12 (Asia/Aden)

The owner explicitly directed: “اجعل النماذج المصورة للتصميم مرجعية حقيقية لهيكل البرنامج وليست مجرد اقتراح…”.

**Status: owner-approved, mandatory structural and visual implementation baseline v1.1.** It supersedes v1.0 for future UI work, while retaining v1.0 as historical reference in Git. The actual approved visual source is [Hadramout-MikroTik-UI-Review-v1.1.html](Hadramout-MikroTik-UI-Review-v1.1.html), exact Git blob `e3cf72f926bcf82eafa5486fc34ab1f9958703d4`, SHA-256 `3181a8cabaa1b53353743042ec8d1e40795881f5a0264bf3261c2228c4bae63a`. The 17 pages and the dark-theme sample are the visual target, not optional suggestions. See [visual asset manifest and acceptance rules](UI-V1.1-IMPLEMENTATION-CONTRACT.md) for the mapping, image hashes, and required PR evidence. The original HTML label “مراجعة تصميم v1.1” is retained byte-for-byte as delivered; this document establishes its approved status.

Use the approved models to implement the shared native WPF shell, navigation, component hierarchy, page arrangements, primary/secondary action locations, and both themes. No unapproved structural redesign, invented alternative UI, duplicate top-level pages, or silent removal of existing functions. Actual operator feedback may justify a documented and owner-approved structural revision. Normal responsive/DPI/accessibility adaptations that preserve the structure are permitted and documented. Keep existing security, capability, licensing, roadmap, local-only and test gates; unsupported operations must remain clearly disabled or explicitly unavailable. Demo data and demo actions are not functionality. No HTML runtime in the application.

## Historical v1.0 baseline (2026-12-10)

Owner request: design all application screens using all approved references and establish the designs as the primary structural reference. This is a design baseline for future independent native WPF/XAML/MVVM implementation, not an operational feature release or change of technical architecture. Continue the existing approved roadmap, field qualification and exact-head CI gates.

## Owner approval — 2026-12-10 (Asia/Aden)

The owner reviewed the delivered models and explicitly approved retaining them as the primary structural reference for Hadramout MikroTik: “ممتاز… احفظها كمرجعية لهيكل البرنامج واي تعديلات سنتخذها عند اي ملاحظات عند المعاينة والفعلية…”.

**Historical status: owner-approved v1.0 (superseded by v1.1 above).** Use the complete seventeen-screen reference and both visual themes as the starting point for every native WPF page and component. Preserve the existing approved nine reference families and feature-level traceability. Do not replace this baseline with arbitrary alternative designs. Revise individual layouts or controls when actual Windows/device preview and operator feedback reveal issues, documenting the observed issue, affected UI-ID, reason, approved change and visual regression evidence. Preserve original v1.0 in Git history and keep subsequent reference versions synchronized with accepted changes. This approval concerns visual structure and design, not untested production functionality, field acceptance, remote mutations or a change of application architecture. Follow existing roadmap and exact-head CI gates.

## Historical v1.0 visual source and evidence

- [Interactive offline visual reference](Hadramout-MikroTik-UI-Reference.html): 16 workspace pages plus login; light and dark themes, collapsed rail, demo navigation and literal demo table search. All actions are demonstrative, no networking, credentials, persistence or application writes. Open locally in a browser; never embed the prototype as the production application.
- Exact HTML Git blob `169f61cf516e2d8a7dce4c37cb918d6fd1188b58`, SHA-256 `1b240d515df8cf07e61052765e92f81c46c94999c5792dbc4d216a8863d6ab2d`. PDF visual review (18 pages, including night theme) and overview image provided separately and retained in the user's file library as `Hadramout-MikroTik-UI-Designs.pdf` and `Hadramout-MikroTik-UI-Overview.jpg`. Current delivered container copies on approval date: PDF SHA-256 `e4ca409a7dc2fc38e526a310ba88be76f9a0174af9b350b2f809d561636b6ce6`, overview JPEG SHA-256 `3c32b0bfae15ff900fa4dc42d4f4cb89f6177dabd4555dc3836170031d909d29`. PDF/JPEG are review derivatives, not committed to this PR. The original interactive HTML is the canonical versioned design source; its local Git blob matches the stored blob exactly.
- Browser-rendered all 17 screens, inspected contact sheet and home screen, verified dark theme toggle, sample row search and navigation at 393×870. Desktop screenshots rendered at width 1440; heights vary to include full content. No actual WPF visual/DPI tests performed. All synthetic values and actions are design examples, not measured data or production capability. Colors, grouping and dimensions below are design choices subject to refinement while preserving the owner's visual identity.

## Shared design system

| Component | Design decision |
|---|---|
| Identity | Glossy navy #06162F/#071F46/#123B6E, electric-blue accents #245A9A/#397FC4, pure-white surfaces #FFFFFF, pale workspace #F0F5FB, dark ink #10264A, restrained blue borders #D3E0EF |
| Night | Dark surfaces #16273C, background #0C1728, text #EEF5FF, accessible semantic statuses; no change to print-paper white |
| Shell | Right RTL rail grouped by workflow, active selection, collapse and scroll when needed; top context site/router/service/last read, explicit connection and freshness state, search, theme switch |
| Typography | Arabic RTL; English digits and LTR isolation for IPs, technical names, IDs, codes and numbers; Arial; readable density, keyboard focus |
| Tables | Reusable toolbar, filtering, sorting, virtualized rows, paging (100 default), explicit empty/loading/error/stale states, selected row details; no fake values |
| Actions | Primary blue, neutral outline, explicit destructive confirmation, disabled unsupported actions, explain reason; no blind retry after ambiguous write |
| Layout | Resizable native WPF, target 1024×768 / 1280×720 / 1920×1080 with DPI acceptance; keep navigation visible, avoid fixed clipping. Prototype's sizing is illustrative |
| Data | Source, timestamp, scope; unknown is not zero; keep reservation, preparation, confirmation, activation, usage, print, sale, and payment distinct |
| Print | Separate white paper palette, physical mm dimensions, image-backed template, actual measured margins, QR only after confirmation; A4/A5/58/80/custom, PDF/Excel/CSV |
| Safety | No production router or real data accessed by prototype; retain existing consent/capability/role and field gates. No mandatory cloud or web runtime |

## Screen-by-screen mapping

| ID | Page | Structure and functional target | Reference basis |
|---|---|---|---|
| UI-00 | تسجيل الدخول | Local/existing VPN, host, default API 8728, username, masked password, explicit opt-in save, optional advanced API-SSL, saved connection selection and connect/close; no login history expander or optional metadata / read-only checkbox | Hadramout, NajimCard; transport principles Tik4Net/KC.Tik4Net |
| UI-01 | الرئيسية | KPI cards, card status, connected sessions, verified traffic and usage charts, latest operations, drill-down | NajimCard dashboard, Hadramout, Pikro |
| UI-02 | الشبكات والاتصالات | Sites, routers, saved profiles, connection type/version/reachability, details and explicit refresh | Hadramout, NajimCard, Pikro, MikroTik Manager prior audit |
| UI-03 | خدمات الراوتر | Capability summary and routing to four separate service pages | Voucher Manager, MikhMon CE, MikroTik Manager prior audit |
| UI-04 | Hotspot | User grid, profiles, active sessions, hosts/IP binding, lifecycle and guarded mutations | MikhMon CE, Pikro, Hadramout |
| UI-05 | User Manager v6 | Users/customers/profile owners/profiles/limitations/sessions, separate quota and lifecycle | Voucher Manager, Hadramout, NajimCard |
| UI-06 | User Manager v7 | Users/groups/profiles/limitations/sessions, backend-specific scope | Voucher Manager family split per prior audit; MikroTik Manager prior audit |
| UI-07 | PPPoE | Subscribers, profiles, sessions, address and rate, explicit lifecycle | Hadramout, baseline PPPoE requirements |
| UI-08 | الباقات | Local plan and actual profile mapping; price/currency, separate time/data/rate, unlimited option, per-plan settings, named template assignment and unlink | Voucher Manager, MikhMon CE, PHPNuxBill, NajimCard |
| UI-09 | الكروت والدفعات | Three login modes, quantity/length/alphabet, protected preparation, status review, safe resume, archive | Hadramout, Pikro, MikhMon CE, Voucher Manager |
| UI-10 | الجلسات والمتصلون | Filtered backend-specific sessions, observed counters/time, explicit disconnect only after verified scope | MikhMon CE, Voucher Manager, NajimCard |
| UI-11 | التصميم والطباعة | Image-backed editable templates, preview, paper sizes, independent field positions/sizes, enlarged card preview and mouse drag, three preview modes, named templates, QR, confirmed-only print and export | MikhMon CE voucher tree, Hadramout/NajimCard, baseline requirements |
| UI-12 | المبيعات والمحاسبة | Sales/POS/distributors/invoices/expenses/accounting, separate collection and activation | PHPNuxBill, Pikro |
| UI-13 | التقارير | Technical/financial range, site/service/plan scope, reconciliation and exports | PHPNuxBill, Pikro; baseline reporting |
| UI-14 | مراقبة الشبكات | CPU/RAM/uptime, time series, multi-site topology, alert and missing samples | NajimCard dashboard, Pikro router navigation, MikroTik Manager prior audit |
| UI-15 | الإعدادات | Local preferences, appearance, language, roles, audit, backup/restore and updates | Hadramout, NajimCard, baseline |
| UI-16 | التشخيص | Read-only probes, typed errors, incomplete reads distinct from success, redacted logs | Tik4Net, KC.Tik4Net, Voucher Manager, MikroTik Manager prior audit |

No claim that each reference implements every listed option. These are independently designed targets informed by sources and approved baseline. The sixteen pages remain the existing top-level workspace; subordinate operations may use tabs/dialogs rather than duplicate navigation entries. For implementation, make a shared ResourceDictionary and reusable native components, then group integration work per related feature. Each UI PR should name UI-ID, relevant source and baseline, include actual screenshot/keyboard/DPI checks and tests where feasible; no regression in current functions. Do not merge until exact-head Windows Core and Windows Release succeed with four independently verified packages and SHA256SUMS; then validate exact Main.

## Reference re-review, 2026-12-10

Reopened at pinned revisions from [REFERENCE-TRACEABILITY](../REFERENCE-TRACEABILITY.md) and [REFERENCE-AUDIT](../REFERENCE-AUDIT.md):

- [Hadramout login](https://github.com/salehbinamrat/Hadramout/blob/bdfb355b1dbaf8f868d811ea55d4c1af26eb3a37/ui/login.py): compact operator connection, history, show/save options and distinct brand; no legacy credential import or verification bypass.
- [NajimCard shell](https://github.com/salehbinamrat/NajimCard/blob/38211ffa4372ab241e94588c46f7f9478c54a33e/src/NajmCard.Desktop/MainWindow.xaml) and [dashboard](https://github.com/salehbinamrat/NajimCard/blob/38211ffa4372ab241e94588c46f7f9478c54a33e/src/NajmCard.Desktop/Views/DashboardView.xaml): grouped right navigation, compact status cards, current sessions, CPU/RAM/uptime; our navy/white identity is different.
- [MikhMon CE menu](https://github.com/kenweill/mikhmon-ce/blob/1a757add705b142b66c5e8e3e232c46649ce3a3d/include/menu.php): explicit users/profiles/active/hosts/IP binding/quick-print organization; actual print implementation to be reviewed at feature gate.
- [Pikro sidebar](https://github.com/digino/pikro/blob/d4661c32110ee1dc0b633e864aabc717234a553f/web/src/components/AppSidebar.vue): selected route, grouping and router/profile/voucher navigation; durable batch/ledger evidence in prior audit.
- [PHPNuxBill voucher](https://github.com/hotspotbilling/phpnuxbill/blob/157ca373863cb593676598810126a976cf205bca/system/controllers/voucher.php): invoice and voucher activation views remain distinct; accounting details from prior audit and baseline, not a new full audit.
- [Voucher Manager UM strategy](https://github.com/ashrafeldawody/mikrotik-voucher-manager/blob/5ff0d70765049eaeb2060cda0a0783c45c2a5dac/src/strategies/usermanager.ts): v6 users/profiles/limitations/owner scope; family comparison from prior audit.
- MikroTik Manager pinned revision `0094630a3e7085d0cb58f2b7df6bd66bd9fe3c61` source returned 404 on re-review. Retain its prior audit of isolation and typed failures; no fresh source or visual claim.
- [Tik4Net timeout test](https://github.com/danikf/tik4net/blob/7406d81732d2139dc420097b5754e90c6b328bb4/tik4net.unittests/Api/ApiPartialResponseOnTimeoutTests.cs): incomplete response diagnostics; never treat partial table as verified.
- [KC.Tik4Net README](https://github.com/KCTech-Lab/KC.Tik4Net/blob/9d769b5b53b1e7aacfeffcc66beb64a40b282633/README.md): async-only, cancellation, tested on v7.21.x; no v6 proof.

Retain all original reference families, license checks and field gates. No upstream code copied. This design reference does not authorize changes outside the project or remote writes.
