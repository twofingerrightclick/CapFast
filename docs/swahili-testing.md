# Translation & model testing

For the local Silero speech detector and speech gate, start with [local sample-audio validation](local-speech-validation.md). The tools below evaluate cloud speech recognition, translation models, and live caption display.

## Primary test suite (3×30s General Conference + short FLEURS)

Use [evaluate-translation-suite.mjs](../scripts/evaluate-translation-suite.mjs) to benchmark new transcription or translation models in both **Swahili → English** and **English → Swahili**:

- **`talk-30s`**: six 30-second General Conference clips at matching offsets (0:30, 6:33, 11:37)—three Swahili in [sampleTalk/swa-extracted/](../sampleTalk/swa-extracted/) and three English in [sampleTalk/eng-extracted/](../sampleTalk/eng-extracted/). Both sets are extracted locally from the supplied talk MP4s via `python3 scripts/extract-sample-talk.py --lang swa|eng`.
- **`fleurs-short`**: the 12 short FLEURS sentences in [swahili-pack/manifest.json](../swahili-pack/manifest.json) in both directions (mono 16 kHz float32 WAV for Swahili audio; parallel text pairs for both directions).

In `two-stage` mode, each 30-second audio clip is transcribed once through `gemini-3.5-transcribe-live` (matching CapFast's `VERBATIM` setup with `en-US`, `sw-KE`, `fr-FR` hints), and those exact recognized chunks are translated through every candidate model using CapFast's multilingual JSON schema (`previousSource` + `sourceToTranslate`, `thinkingLevel: "low"`, 4,096-token cap). This isolates translation-model quality from ASR run-to-run variance.

Default is dry-run (no credentials read, no API calls). Pass `--run` to execute; the script reads `GEMINI_API_KEY` or `GOOGLE_API_KEY` from the environment or `.env`:

```sh
# Preview the clips and configuration without calling Google
node scripts/evaluate-translation-suite.mjs --suite all --mode both

# Benchmark two-stage models + direct Live Translate on the 6×30s General Conference clips
node scripts/evaluate-translation-suite.mjs --suite talk-30s --mode both \
  --models gemini-3.8-flash,gemini-4-hydrogen --live-model gemini-4-live-translate --run

# Run the full suite (30s conference talks + 12 short FLEURS clips) for two-stage models
node scripts/evaluate-translation-suite.mjs --suite all --mode two-stage \
  --models gemini-3.8-flash,gemini-4-hydrogen --run

# Single direction or short FLEURS only
node scripts/evaluate-translation-suite.mjs --suite fleurs-short --direction en-to-sw \
  --models gemini-3.8-flash,gemini-4-hydrogen --run
```

Each run writes `results.json` and a side-by-side `report.md` under `artifacts/translation-suite/<timestamp>/`.

When reviewing outputs, check preservation of meaning, church/proper names, numbers, negation, omissions, and invented words. No automated BLEU/WER score or LLM judge is used.

## Recorded model comparisons

### 2026-12-06: Gemini 4 evaluation (`gemini-4-hydrogen`, `gemini-4-neon`, `gemini-4-live-translate`)

Evaluated on the 6×30s General Conference clips (`talk-30s`) and the 12 short FLEURS sentences (`swahili-pack`):

- **Two-stage latency (CapFast multilingual JSON schema on `talk-30s`):**
  - `gemini-3.8-flash`: **2.18s** median SW → EN (1.73–2.97s), **2.29s** median EN → SW (1.54–2.97s).
  - `gemini-4-hydrogen`: **2.47s** median SW → EN (1.72–2.71s), **2.38s** median EN → SW (1.54–3.55s).
  - `gemini-4-neon` (tested on FLEURS): **5.43s** median SW → EN (up to 23.2s) and **6.09s** median EN → SW—too slow for CapFast's 4-second hedge and 12-second timeout.
- **Two-stage quality (`gemini-3.8-flash` vs `gemini-4-hydrogen`):**
  - On **EN → SW**, both handled church terminology well (*"a Wary Stake President"* → *Rais wa Kigingi Mwenye Tahadhari*), with `gemini-4-hydrogen` producing slightly more natural Swahili phrasing and fewer untranslated loanwords.
  - On **SW → EN**, both were closely matched; remaining errors on the 30-second talks came primarily from `gemini-3.5-transcribe-live` mishearing proper names and Swahili phrases (e.g., *Dallin H. Oaks* → *Dkt. H.O.K*, *Akihisi mlango kufunguka* → *Haki simlango kufunguka*).
- **Direct `gemini-4-live-translate`:**
  - Startup latency improved from >3s (3.5) to **1.6–1.7s**, and overall coherence beat `gemini-3.5-live-translate-preview`.
  - Still produced severe meaning errors in both directions on the 30-second conference talks (*"We saved a seat just for you"* → *"Tunasema kwa mbegu..."*; *"a Wary Stake President"* → *"rais mwenye hekima"*; *"Pia tumeimarishwa"* → *"Also, we were finished"*) and on hard FLEURS clips. Two-stage remains the right architecture for CapFast.

### 2026-10-09: Initial baseline (`gemini-3.8-flash`, `gemini-3.1-pro-preview`, `gemini-3.5-live-translate-preview`)

- Text-only FLEURS comparison (`artifacts/swahili-eval/comparison.md`): `gemini-3.8-flash` (1.65s median) vs `gemini-3.1-pro-preview` (5.26s median); Cloud Translation LLM returned HTTP 403 on access check.
- Audio comparisons (`artifacts/swahili-audio/comparison.md`, `artifacts/sample-talk/comparison.md`): two-stage (`gemini-3.5-transcribe-live` → `gemini-3.8-flash`) was consistently more intelligible than `gemini-3.5-live-translate-preview`.

## Specialized tools

### C# audio replay harness (`tools/CapFast.AudioEval`)

Links CapFast's actual C# WebSocket setup, transcript parsers, source buffering, and `FlashTextTranslator` to replay WAV manifests at real-time speed without microphone capture or the UI:

```sh
dotnet build tools/CapFast.AudioEval/CapFast.AudioEval.csproj
dotnet tools/CapFast.AudioEval/bin/Debug/net10.0/CapFast.AudioEval.dll --run --output artifacts/my-two-stage-test
dotnet tools/CapFast.AudioEval/bin/Debug/net10.0/CapFast.AudioEval.dll --run --manifest sampleTalk/swa-extracted/manifest.json --output artifacts/my-talk-test
```

Without `--run`, no requests are sent. `--clip-id 1581` selects one clip; `--normalize-audio` is a diagnostic option for very quiet FLEURS clips (around −66 dBFS RMS).

### Legacy single-direction Python text script (`scripts/evaluate-swahili.py`)

Evaluates SW → EN only on `swahili-pack` (supports Gemini and Cloud Translation TLLM):

```sh
python3 scripts/evaluate-swahili.py --self-test
python3 scripts/evaluate-swahili.py --provider gemini --model gemini-3.8-flash --run
python3 scripts/evaluate-swahili.py --provider tllm --project YOUR_PROJECT_ID --limit 1 --run
```

Results write under `artifacts/swahili-eval/`.

## Manual caption display check through BlackHole (macOS)

1. Open CapFast (paused) and select **BlackHole 2ch** in Settings.
2. In macOS Sound settings, set **BlackHole 2ch** as the output device (note your previous output to restore afterward), or use the optional Swift helper (`tools/PlayToDevice.swift`) to target BlackHole without changing the system output:

   ```sh
   artifacts/PlayToDevice --play sampleTalk/swa-extracted/middle-30s.wav BlackHole2ch_UID
   ```

3. Click **Start captions** in Settings and play a test clip or playlist:

   ```sh
   afplay sampleTalk/swa-extracted/middle-30s.wav
   # or the 12-clip FLEURS playlist:
   afplay swahili-pack/playlist.wav
   ```

4. Watch captions for dropped phrases, meaning errors, display timing, and readability, then click **Pause captions** and restore your macOS output device.

Dataset attribution and selection details for `swahili-pack` are in [swahili-pack/README.md](../swahili-pack/README.md).
