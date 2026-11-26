# Microsoft Store Certification & Safety Audit (Local Models)

Audit date: 2026-11-26
Reference: Microsoft Store Policies version 7.20 (https://learn.microsoft.com/en-us/windows/apps/publish/store-policies), specifically Section 10.2 (Security, including 10.2.2 dynamic code inclusion and PE digital signing rules) and Section 10.2.7 (clean uninstall).

## Policy Findings & Architecture Decision

1. **No runtime download of native PE executables (`.dll`) in Store MSIX builds (Policy 10.2 / 10.2.2)**
   - Section 10.2 requires that every Portable Executable (`PE`) binary in a product be signed chaining to a Microsoft Trusted Root CA (handled automatically by Microsoft Store signing for everything inside the submitted `.msix`) and forbids downloading unreviewed code at runtime that alters executable behavior.
   - Previously, `LocalStt.DownloadRuntime()` downloaded `moonshine_voice-0.1.6-py3-none-win_amd64.whl` from PyPI at runtime and unpacked `moonshine.dll` and `onnxruntime.dll` into `%APPDATA%\Yappity\models\runtime`.
   - **Fix applied:**
     - `build-msix.ps1` now fetches `moonshine_voice-0.1.6-py3-none-win_amd64.whl` at package build time into `.tools\`, verifies its exact SHA-256 (`29A54F9249D41735DB62B1F97272905CF114554F293C166F0F4F81655A4A2CFC`), and bundles `moonshine.dll` and `onnxruntime.dll` directly inside `bin\msix\` next to `Yappity.exe`. Every PE binary is now inside the Store-signed package.
     - `LocalStt.ActiveRuntimeDir()` prefers bundled DLLs in `AppDomain.CurrentDomain.BaseDirectory`, and when `StoreApp.IsPackaged == true`, `LocalStt.EnsureDownloaded()` refuses to download native DLLs at runtime.
     - Standalone GitHub `.exe` builds stay tiny (~750 KB) and only download the SHA-256 verified runtime wheel if needed when a user clicks **Install** on a local model.

2. **Pure data model weights over HTTPS + SHA-256 verification**
   - Only non-executable Moonshine data files (`*.ort`, `streaming_config.json`, `tokenizer.bin`) are downloaded when the user clicks **Install** (or the one-click `Install Tiny` alert).
   - Every URL is hardcoded HTTPS (`https://download.moonshine.ai/...` over TLS 1.2), and every file is checked for both exact byte count and exact SHA-256 hash inside a unique `.tmp.<guid>` folder before `ReplaceDir` swaps the staged directory into place via `Directory.Move` with rollback to a `.bak.<guid>` directory on failure (not a single atomic OS rename).
   - Corrupted or partial downloads never overwrite an existing working model and clean up temporary folders automatically.

3. **Sandboxed storage, zero elevation, and clean uninstall**
   - Model files and settings live strictly under `Store.ModelsDir` (`%APPDATA%\Yappity\models`). Under a Microsoft Store MSIX container (`Windows.FullTrustApplication`), Windows transparently redirects `%APPDATA%\Yappity` into the per-user package container (`%LOCALAPPDATA%\Packages\PaulMartinAblaza.Yappity_<pfn>\LocalCache\Roaming\Yappity`), with zero writes to `Program Files`, shared folders, or system registry keys, and zero UAC/admin prompts.
   - **Remove** and **Turn off** are disabled while recording or transcribing so native streams are never unloaded mid-inference. On standalone builds, removing a model deletes its weight directory immediately; if the runtime DLLs are not loaded yet it also deletes `runtime/`, otherwise it leaves `runtime/` (and its `.ready` marker) intact so same-session reinstalls still work and `CleanupUnusedRuntimeOnStartup()` removes the unused `runtime/` folder on the next launch.
   - Uninstalling the Store app via Windows Settings removes the MSIX package folder (including bundled DLLs) and the entire per-app virtualized container (`LocalCache\Roaming\Yappity\models`), leaving nothing behind on the user's PC.
