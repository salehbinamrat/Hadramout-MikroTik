# Hadramout-MikroTik repository guidance

For all UI work, the owner-approved v1.1 visual models are the mandatory primary design reference. Read [the approved baseline](docs/references/ui/UI-DESIGN-BASELINE.md), [implementation contract](docs/references/ui/UI-V1.1-IMPLEMENTATION-CONTRACT.md) and open the relevant page in [the exact offline visual reference](docs/references/ui/Hadramout-MikroTik-UI-Review-v1.1.html) before implementation.

Follow the [master plan](docs/roadmap/MASTER-PLAN.md), [requirements](docs/requirements/BASELINE.md), [reference traceability](docs/references/REFERENCE-TRACEABILITY.md) and existing field safety gates. No arbitrary redesign, HTML production UI or silent removal of functionality. Document UI-ID, concrete reference benefit, actual visual evidence or NOT RUN, and deviations. Structural changes require owner approval. Keep native WPF, Arabic RTL, English digits, glossy navy/white and night theme. Never claim demo data is actual functionality.

Exact-head Windows Core and Windows Release must pass in parallel; Release tests before packaging x86/x64 Portable and Installer, four independently verified artifacts and SHA256SUMS. No merge on failure or missing checks. Verify exact main after merge.
