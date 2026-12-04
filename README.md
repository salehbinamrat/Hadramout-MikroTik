# Hadramout MikroTik | حضرموت مايكروتيك

Independent MikroTik network management, voucher generation, printing and billing project.

Status: development and isolated-lab connection qualification (P15). Automated Windows checks are not production readiness or physical RouterOS compatibility acceptance.

All subsequent changes must use pull requests and pass Windows Core and Windows Release before merging to main. Never commit credentials, router addresses or customer data.

## Windows downloads / تنزيل نسخ Windows

From a successful Windows Release run, download the needed file individually under **Artifacts**. New runs after the separate-upload change use the original file directly (no additional ZIP wrapper):

| File | Use |
|---|---|
| `HadramoutMikroTik-x86-Portable.zip` | 32-bit Portable — extract the ZIP and run the application; no installer |
| `HadramoutMikroTik-x86-Setup.exe` | 32-bit Installer — run the EXE |
| `HadramoutMikroTik-x64-Portable.zip` | 64-bit Portable — extract the ZIP and run the application; no installer |
| `HadramoutMikroTik-x64-Setup.exe` | 64-bit Installer — run the EXE |
| `SHA256SUMS.txt` | Verify the four package SHA-256 hashes. |

Only use packages from a successful run on the intended commit; older runs may have one combined artifact. Test/smoke evidence artifacts are not program downloads. Actual isolated LAN/VPN qualification remains required: [P15 field checklist](docs/testing/P15-CONNECTION-FIELD-QUALIFICATION.md).
