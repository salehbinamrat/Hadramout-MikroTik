# v1.1 — mandatory visual implementation contract

Approved by the owner on 2026-12-12. The delivered pictures and their exact versioned visual source determine page structure. This is a development requirement, not a claim that the entire application is implemented or field-qualified.

## Canonical source

[Exact approved HTML visual source](Hadramout-MikroTik-UI-Review-v1.1.html) — Git blob `e3cf72f926bcf82eafa5486fc34ab1f9958703d4`, SHA-256 `3181a8cabaa1b53353743042ec8d1e40795881f5a0264bf3261c2228c4bae63a`. Offline design specimen only; no network, persistence, credential input or actual operations required. Open locally and use the navigation, or select the indicated hash (e.g. `#print`). The v1.0 source is retained unchanged. The rendered visual assets supplied in the conversation are the same approval set; hashes below identify the original delivered files, not future browser re-renders. Binary images/PDF/ZIP are not stored in this Git change; exact source and manifest are. Do not claim those binaries are committed.

| UI-ID | Page | Prototype hash | Delivered picture |
|---|---|---|---|
| UI-00 | تسجيل الدخول | #login | UI-00-login.png |
| UI-01 | الرئيسية | #home | UI-01-home.png |
| UI-02 | الشبكات والاتصالات | #networks | UI-02-networks.png |
| UI-03 | خدمات الراوتر | #services | UI-03-services.png |
| UI-04 | Hotspot | #hotspot | UI-04-hotspot.png |
| UI-05 | User Manager v6 | #um6 | UI-05-um6.png |
| UI-06 | User Manager v7 | #um7 | UI-06-um7.png |
| UI-07 | PPPoE | #pppoe | UI-07-pppoe.png |
| UI-08 | الباقات | #plans | UI-08-plans.png |
| UI-09 | الكروت والدفعات | #cards | UI-09-cards.png |
| UI-10 | الجلسات والمتصلون | #sessions | UI-10-sessions.png |
| UI-11 | التصميم والطباعة | #print | UI-11-print.png |
| UI-12 | المبيعات والمحاسبة | #sales | UI-12-sales.png |
| UI-13 | التقارير | #reports | UI-13-reports.png |
| UI-14 | مراقبة الشبكات | #monitor | UI-14-monitor.png |
| UI-15 | الإعدادات | #settings | UI-15-settings.png |
| UI-16 | التشخيص | #diagnostics | UI-16-diagnostics.png |
| Theme sample | الوضع الليلي | #home + theme toggle | UI-17-home.png |

## Required implementation and review

1. Before editing a UI, open the exact v1.1 page; identify the affected UI-ID(s), page hierarchy, control order, grouped navigation, action placement and corresponding approved upstream references. Use native WPF/XAML/MVVM and shared ResourceDictionary/components. Do not replace the model by a generic layout or remove working features.
2. Compare actual WPF screenshots with the approved page, including normal, empty, busy, error and unsupported states as relevant. Check Arabic RTL, LTR English numerals/IP/IDs, navigation, keyboard/focus, light/dark themes and no clipping at 1024×768, 1280×720 and 1920×1080 and representative DPI. Record differences and actual checks; if unavailable, explicitly mark NOT RUN. A design comparison alone never qualifies operational behavior.
3. Document each PR's reference benefit (source/revision/file, behavior, adaptation, tests), UI-ID, exact baseline revision, implemented versus gated functionality, visual evidence or missing evidence, and regressions. Do not activate demo or unsupported controls as working functions. Preserve existing database, transport, credential, safety, role and field gates.
4. Structural or identity change requires owner approval and a versioned design update, reason and screenshot comparison. Layout accommodations for accessibility, DPI and actual available data that preserve the approved structure may be documented without replacing the reference. Keep historical versions.
5. Merge only after exact-head Windows Core and Windows Release succeed; Release tests precede x86/x64 Portable and Installer, all four independently verified with SHA256SUMS. Verify exact Main after merge. Do not represent missing manual visual or physical RouterOS/printer acceptance as completed.

## SHA-256 of delivered visual files

```text
b3e76101a6682d5579ea4fa219f3db066753169fc3c22fb69b2c1bf48dd292ce  Hadramout-MikroTik-UI-Designs-v1.1.pdf
531cb84bcec1b4881877475df1a810a4a193975297b37d59e8e83923afa0550f  Hadramout-MikroTik-UI-Overview-v1.1.jpg
e6990e1d98fba2b1d7fdf0e859e5ed53d10a943fbc749f51026bdf79b4aad186  Hadramout-MikroTik-UI-Screens-v1.1.zip
b4bcdb2ba1bb2be65dfe59042dca39af8a0595bd07c692e5218e1730bee5130f  UI-00-login.png
1a1ff8dc50e374198567ac1b477155acade317fb3bd12caca2a321b6f7fdeb66  UI-01-home.png
29350d971c23b7bfc835b97c2e5f0bda1396fd0e47b6c70236309361af2b86e3  UI-02-networks.png
422929983363d38a6d2387d684abafc76b4072c997822054881f60bac1438885  UI-03-services.png
6e802ba62ec92f14176f0518a3d8f44cb05b235d755b3dcf6ae64261a322ae9b  UI-04-hotspot.png
705449a78ff9ad2376101122a129e04739e7f2616787779483afa5219ab528ce  UI-05-um6.png
328c9ccc8eebeeb9659c51e4cd61670114e5cc0bfbcd6231d397d97a7565584e  UI-06-um7.png
53652526da77aedf03be3c3fb957a4f4170fea9776d2fe2ae9e8781a5a85474f  UI-07-pppoe.png
5535a4819f73715e3fd350225dec8ce489c73ac266063ef2883d99914398920d  UI-08-plans.png
57406e2374c2e5957104f07b7692eaddf9853181ba98c8922223331da24baca5  UI-09-cards.png
09b9ac1522f202ae5f579a6a0064117cc6f5fd36cab0f2b4d7fe091cb6fd4576  UI-10-sessions.png
959d0651d7c926d40884b9a0c98c586e410931227186812446b4f8c02b1a6bc6  UI-11-print.png
e318eb468725730f6ed70b256f83bab27381431e8e7b971d512ce128f7bcf53f  UI-12-sales.png
0b5ced934becfa45d437c38ab293104bb513560c3bd32c9c20d8111562f8e203  UI-13-reports.png
b474e2dc203fb20e7dcf3dcec6eac2b9cac5c9311458b3ee3350d4a5b7e7b4ae  UI-14-monitor.png
2a5b42c7caba6a0f137e772249055569f47cedaa05775b01fa81648dffe09e14  UI-15-settings.png
a52234a9cf05869fc561eb87a486e9ea1b54e9fb6283fe1866f42aa90e3ed682  UI-16-diagnostics.png
d89b6390296e95dc9f654da31a5584eabb5d96d8ce0a2f64f31c7f9b4c11b9a1  UI-17-home.png
```
