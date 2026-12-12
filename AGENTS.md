# Hadramout-MikroTik repository guidance

For all UI work, the owner-approved v1.1 visual models are the mandatory primary design reference. Read [the approved baseline](docs/references/ui/UI-DESIGN-BASELINE.md), [implementation contract](docs/references/ui/UI-V1.1-IMPLEMENTATION-CONTRACT.md) and open the relevant page in [the exact offline visual reference](docs/references/ui/Hadramout-MikroTik-UI-Review-v1.1.html) before implementation.

Follow the [master plan](docs/roadmap/MASTER-PLAN.md), [requirements](docs/requirements/BASELINE.md), [reference traceability](docs/references/REFERENCE-TRACEABILITY.md) and existing field safety gates. No arbitrary redesign, HTML production UI or silent removal of functionality. Document UI-ID, concrete reference benefit, actual visual evidence or NOT RUN, and deviations. Structural changes require owner approval. Keep native WPF, Arabic RTL, English digits, glossy navy/white and night theme. Never claim demo data is actual functionality.

Exact-head Windows Core and Windows Release must pass in parallel; Release tests before packaging x86/x64 Portable and Installer, four independently verified artifacts and SHA256SUMS. No merge on failure or missing checks. Verify exact main after merge.

## Owner-approved engineering refactoring programme

Follow [REFACTORING-PROGRAM.md](docs/roadmap/REFACTORING-PROGRAM.md) as the sequential engineering improvement track. Start with R1 (MVVM, DI/lifetimes, infrastructure organization), then R2 safety/backup/audit/transport, R3 print/export/performance, R4 integration/release/documentation. Add small separately gated PRs and preserve the existing domain/physical acceptance roadmap. The Desktop.Tests project must run in both existing Windows paths before packaging. Do not confuse managed generation leases with DbContext lifetime, or introduce parallel schema migrations. No runtime HTML, warnings/audit suppression, credential/customer data, production router mutation, unsafe replay, branch deletion or release publication without separate authorization. Check main and existing PRs before starting; never overwrite concurrent work.
