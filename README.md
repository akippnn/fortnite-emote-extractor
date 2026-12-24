# fortnite-emote-extractor

Headless cross-platform (macOS ARM64 / Linux / Windows) CLI to extract **every Fortnite emote animation, skeleton, and audio track** directly from Epic's live On-Demand CDN — without Windows or a local Fortnite installation.

Built on top of [`h4lfheart/FortnitePorting`](https://github.com/h4lfheart/FortnitePorting), [`CUE4Parse`](https://github.com/FabianFG/CUE4Parse), and `EpicManifestParser`.

## What it extracts

- **Animations (`.psa`)** — ActorX animation sequences for all `AthenaDanceItemDefinition` (plus `SparksJamEmoteItemDefinition`, `PiggybackDanceItemDefinition`, `AthenaAdHocSquadsJoinDanceItemDefinition`, `FortEmoteItemDefinition`) assets, including:
  - Male Medium, Female Medium, Male/Female Large/Small `AnimationOverrides`, `FrontEndAnimation`, and `DataList` montage variants
  - Full montage section trees + unreachable/secondary sections (outros, alternate slots)
  - Additive corrective baking (`AdditiveCorrective` slot layered onto base pose sequences)
- **Skeletons (`.psk`)** — ActorX skeletons referenced by each emote montage
- **Audio (`.ogg`)** — Emote music and SFX from `FortAnimNotifyState_EmoteSound` (`SoundCue` trees & `MetaSoundSource` graphs) decoded from Fortnite's `.rada` / `.binka` / `.adpcm` formats into gapless-looping Ogg Vorbis
- **Metadata (`index.json` + `group_emotes.json`)** — Unified manifest mapping every emote ID, display name, description, gameplay tags, Unreal Engine choreography properties (`bGroupEmote`, `bGroupAnimationSync`, `GroupEmotePositionOffset` XYZ, yaw offsets, `GroupEmoteToStartLeader`/`Follower`/`*IfBothOwn`, `bMovingEmote`, `WalkForwardSpeed`, `CustomDanceAbility`), variants, section timing, loop flags, `.psa`/`.psk` paths, and `.ogg` audio cues, plus a curated `group_emotes.json` for synced/multiplayer emotes.

## Prerequisites

- **.NET 10 SDK** (`dotnet --version`)
- **CMake** + C++ compiler (Xcode CLT on macOS, `build-essential` on Linux) — needed to compile `CUE4Parse-Natives` with ACL animation decompression
- **For audio extraction (`.ogg`):**
  - `vorbis-tools` (`oggenc`) or `ffmpeg` (with `libvorbis`)
  - On macOS/Linux: **Wine** or **CrossOver** to invoke FortnitePorting's bundled `radadec.exe` / `binkadec.exe` decoders for RAD/Bink Audio
- **Python 3** (or `uv`) for merging batch indexes (`scripts/merge-index.py`)

On macOS:
```bash
brew install cmake vorbis-tools ffmpeg
```

## Setup & Build

```bash
git clone https://github.com/akippnn/fortnite-emote-extractor.git
cd fortnite-emote-extractor
./scripts/setup.sh
```

`setup.sh` initializes `FortnitePorting` + `CUE4Parse` + `ACL` submodules, compiles `CUE4Parse-Natives` natively (with AppleClang compatibility flags on macOS), downloads `vgmstream-cli` if needed, and builds `EmoteExtractor` in Release mode.

## Usage

### Single-emote / smoke test

```bash
# Extract animations for a single emote
./src/EmoteExtractor/bin/Release/net10.0/EmoteExtractor --filter EID_Floss --out ./out

# Extract audio for a single emote
./src/EmoteExtractor/bin/Release/net10.0/EmoteExtractor --sounds-only --filter EID_Floss --out ./out

# Extract only Unreal Engine group/traversal metadata for all emotes (fast, no animations/audio)
./src/EmoteExtractor/bin/Release/net10.0/EmoteExtractor --metadata-only --out ./out
uv run python scripts/merge-index.py --dir ./out
```

### Full catalog extraction (batched, bounded disk cache)

`scripts/extract-all.sh` processes the catalog in 600-emote batches and prunes ephemeral downloaded `.chunk`/`.iopart` files between batches so local disk usage stays bounded (~2–4 GB):

```bash
# Local extraction (animations + sounds + unified index.json)
./scripts/extract-all.sh --out ./out

# Stream directly to a remote NAS over SSH (recommended — full .psa catalog is ~25–35 GB)
./scripts/extract-all.sh \
  --ssh-target "user@nas-host" \
  --ssh-dest "/mnt/data/fortnite-emotes" \
  --flush-mb 40

# Animations only or sounds only
./scripts/extract-all.sh --mode animations --out ./out
./scripts/extract-all.sh --mode sounds --out ./out
```

### Output layout

```text
out/
├── animations/        # Deduplicated ActorX .psa files by Unreal package path
├── skeletons/         # ActorX .psk skeleton files
├── sounds/            # Deduplicated Ogg Vorbis .ogg audio tracks
├── index.json         # Unified metadata index linking emotes -> UE metadata, variants, sections & sounds
├── group_emotes.json  # Curated index of all synced/group emotes with offsets & leader/follower links
├── errors.json        # Any animation/package load errors (e.g. unreleased encrypted pakchunks)
└── sound_errors.json  # Any audio decode errors
```

## Notes

- **Thread-safe manifest streaming:** Uses `CloneableManifestArchive` so concurrent worker threads each get an independent `FFileManifestStream` (avoiding `Position` race conditions under parallel reads).
- **Resumable:** By default, existing non-empty `.psa`, `.psk`, and `.ogg` files (locally or on the remote SSH target) are skipped on re-runs. Pass `--no-resume` to force re-export.
- **License / Credits:** Relies on [`h4lfheart/FortnitePorting`](https://github.com/h4lfheart/FortnitePorting) and [`CUE4Parse`](https://github.com/FabianFG/CUE4Parse) for Unreal Engine parsing and Fortnite manifest/key discovery.
