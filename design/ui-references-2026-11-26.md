# UI References for Live Words and Local Model Install

Notes gathered on 2026-11-26 from competitor documentation, community threads, and open-source code while redesigning Yappity's live transcript bubble and Moonshine model controls.

## Sources
- Handy (`cjpais/Handy`):
  - README and docs: https://github.com/cjpais/Handy/blob/main/README.md , https://handy.computer/docs/getting-started.html
  - Overlay component: https://github.com/cjpais/Handy/blob/main/src/overlay/RecordingOverlay.tsx
  - Model selector & progress store: https://github.com/cjpais/Handy/blob/main/src/components/model-selector/ModelSelector.tsx , https://github.com/cjpais/Handy/blob/main/src/stores/modelStore.ts
- Superwhisper:
  - Recording window tour: https://superwhisper.com/docs/get-started/interface-rec-window
  - Model library & picking models: https://superwhisper.com/docs/get-started/choose-your-model
  - Realtime transcription docs: https://raw.githubusercontent.com/superultrainc/superwhisper-docs/86cc0811e7eae16db7adbfc37eea90df9d117ad0/common-issues/realtime.mdx
- Wispr Flow:
  - Dictation flow & visual handshake: https://github.com/vkorost/wispr-flow-field-guide/blob/main/book/chapters/02-the-dictation-model.md
  - Flow Bar docs: https://docs.wisprflow.ai/articles/1790396454-move-and-dock-the-flow-bar-on-desktop

## Patterns Borrowed into Yappity

1. **Separated recording bar and transcript panel (`Bubble.cs`)**
   - Handy keeps a single compact horizontal bar on top (recording dot, animated waveform bars, timer) and places streaming text in its own bounded card below the bar when words arrive.
   - Superwhisper renders a clean realtime transcript box inside its floating recording window while keeping the compact waveform strip scannable.
   - Yappity now uses a top recording bar (`Yappy-chan`, status dot, waveform, timer) with a hairline divider and a darker recessed transcript panel directly underneath (`livePanel`), instead of squeezing grey text beside Yappy-chan.

2. **Committed vs. tentative live words + single clean delivery (`LocalStt.cs`, `Bubble.cs`, `App.cs`)**
   - Neither Wispr Flow nor Superwhisper nor Handy injects keystrokes + backspaces into active apps mid-sentence; all three stream preview text in their floating overlay and deliver the clean finalized text once at the end.
   - Handy visually splits settled `committed` text from mutable `tentative` trailing words so word revisions do not jump around.
   - Yappity now reads Moonshine's `TranscriptLine.is_complete` flag to render settled clauses in crisp foreground text and the active trailing clause in softer grey, then runs Groq/Moonshine + cleanup and delivers the final text once.

3. **Cold-load and missing-model status inside the overlay**
   - Handy tracks model warm-up (`loadingModel`) and shows a status note so a cold start or unconfigured model never looks like a silent failure.
   - Yappity now displays `"Loading Moonshine Tiny..."` during cold load and `"No local model installed. Install Tiny in Settings for live words."` when Live words is enabled with no model installed yet.

4. **Per-model cards with Install, progress bar, size, and one-click Remove (`MainWindow.cs`)**
   - Superwhisper's Models library and Handy's selector pair each model name with its disk size (`MB`), recommended/cloud/local badge, explicit download progress bar, and a one-click delete action.
   - Yappity replaces the single dropdown with explicit rows for **Tiny** (marked `Recommended`, `~60 MB` download, `~120 MB RAM`) and **Small** (`~136 MB` download, `~400 MB RAM`), each with an inline progress bar, `Install` / `Cancel` / `Use` / `Turn off` controls, active pill badge, and one-click `Remove` showing exact freed disk size, plus a highlighted `Install Tiny` callout banner when Live words is on with no model installed.
