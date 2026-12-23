#!/usr/bin/env python3
"""Merge batched EmoteExtractor animation and sound index files into a unified index.json."""

from __future__ import annotations

import argparse
import glob
import json
import os
from datetime import datetime, timezone


def load_json(path: str):
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def main() -> int:
    parser = argparse.ArgumentParser(description="Merge batched EmoteExtractor JSON outputs.")
    parser.add_argument("--dir", required=True, help="Directory containing index.b*.json / sounds_index.s*.json")
    args = parser.parse_args()
    stage = os.path.abspath(args.dir)

    anim_files = sorted(glob.glob(os.path.join(stage, "index.b*.json")))
    sound_files = sorted(glob.glob(os.path.join(stage, "sounds_index.s*.json")))

    index: dict | None = None
    anim_errors: list[dict] = []

    if anim_files:
        emotes_by_id: dict[str, dict] = {}
        meta: dict = {}
        for path in anim_files:
            d = load_json(path)
            meta = {k: d[k] for k in ("fortniteVersion", "manifestVersion", "format") if k in d}
            for e in d.get("emotes", []):
                emotes_by_id[e["Id"].lower()] = e
            err_path = path.replace("index.", "errors.", 1)
            if os.path.exists(err_path):
                anim_errors.extend(load_json(err_path))

        emotes = sorted(emotes_by_id.values(), key=lambda r: r["Id"].lower())
        seen_err: set[tuple] = set()
        dedup_errors = []
        for e in sorted(anim_errors, key=lambda x: (x["EmoteId"].lower(), x["Stage"])):
            k = (e["EmoteId"].lower(), e["Stage"], e["ObjectPath"])
            if k not in seen_err:
                seen_err.add(k)
                dedup_errors.append(e)

        unique_psa: set[str] = set()
        unique_psk: set[str] = set()
        total_variants = 0
        total_sections = 0
        with_anims = 0
        without_montage = 0
        for e in emotes:
            vs = e.get("Variants", [])
            if vs:
                with_anims += 1
            else:
                without_montage += 1
            total_variants += len(vs)
            for v in vs:
                if v.get("SkeletonPath"):
                    unique_psk.add(v["SkeletonPath"])
                for s in v.get("Sections", []):
                    total_sections += 1
                    if s.get("PsaPath"):
                        unique_psa.add(s["PsaPath"])

        index = {
            **meta,
            "extractedAtUtc": datetime.now(timezone.utc).isoformat(),
            "stats": {
                "totalEmotesScanned": len(emotes) + sum(1 for e in dedup_errors if e.get("Stage") == "LoadEmote"),
                "emotesIndexed": len(emotes),
                "emotesWithAnimations": with_anims,
                "emotesWithoutMontage": without_montage,
                "totalVariants": total_variants,
                "totalSectionReferences": total_sections,
                "uniquePsaFiles": len(unique_psa),
                "uniquePskFiles": len(unique_psk),
                "errorCount": len(dedup_errors),
            },
            "emotes": emotes,
        }
        with open(os.path.join(stage, "errors.json"), "w", encoding="utf-8") as f:
            json.dump(dedup_errors, f, indent=2)
    elif os.path.exists(os.path.join(stage, "index.json")):
        index = load_json(os.path.join(stage, "index.json"))

    if sound_files:
        sound_map: dict[str, dict[str, list[dict]]] = {}
        sound_errors: list[dict] = []
        codecs: dict[str, int] = {}
        sound_meta: dict = {}

        for path in sound_files:
            sd = load_json(path)
            sound_meta = {k: sd[k] for k in ("fortniteVersion", "manifestVersion") if k in sd}
            for k, v in sd.get("stats", {}).get("codecs", {}).items():
                codecs[k] = codecs.get(k, 0) + v
            for e in sd.get("emotes", []):
                eid = e["Id"].lower()
                sound_map.setdefault(eid, {})
                for label, s_list in e.get("VariantSounds", {}).items():
                    sound_map[eid][label.lower()] = s_list
            err_path = path.replace("sounds_index.", "sounds_errors.", 1)
            if os.path.exists(err_path):
                sound_errors.extend(load_json(err_path))

        seen_se: set[tuple] = set()
        dedup_sound_errors = []
        for e in sorted(sound_errors, key=lambda x: (x["EmoteId"].lower(), x["Stage"])):
            k = (e["EmoteId"].lower(), e["Stage"], e["ObjectPath"])
            if k not in seen_se:
                seen_se.add(k)
                dedup_sound_errors.append(e)

        if index is None:
            index = {
                **sound_meta,
                "extractedAtUtc": datetime.now(timezone.utc).isoformat(),
                "format": "Ogg Vorbis (ogg)",
                "stats": {},
                "emotes": [
                    {
                        "Id": eid,
                        "Variants": [{"Label": lbl, "Sounds": sl} for lbl, sl in vs.items()],
                    }
                    for eid, vs in sorted(sound_map.items())
                ],
            }

        unique_ogg: set[str] = set()
        total_sound_refs = 0
        emotes_with_sounds = 0
        for emote in index["emotes"]:
            eid = emote["Id"].lower()
            vs_map = sound_map.get(eid, {})
            has_snd = False
            for var in emote.get("Variants", []):
                s_list = vs_map.get(var["Label"].lower(), [])
                var["Sounds"] = s_list
                for s in s_list:
                    total_sound_refs += 1
                    if s.get("OggPath"):
                        unique_ogg.add(s["OggPath"])
                        has_snd = True
            if has_snd:
                emotes_with_sounds += 1

        index["extractedAtUtc"] = datetime.now(timezone.utc).isoformat()
        if anim_files or index.get("stats", {}).get("uniquePsaFiles", 0) > 0:
            index["format"] = "ActorX (psa + psk) + Ogg Vorbis (ogg)"
        index["stats"]["emotesWithSounds"] = emotes_with_sounds
        index["stats"]["totalSoundReferences"] = total_sound_refs
        index["stats"]["uniqueOggFiles"] = len(unique_ogg)
        index["stats"]["soundCodecs"] = codecs
        index["stats"]["soundErrorCount"] = len(dedup_sound_errors)

        with open(os.path.join(stage, "sound_errors.json"), "w", encoding="utf-8") as f:
            json.dump(dedup_sound_errors, f, indent=2)

    if index is None:
        print("[merge-index] No batch index files found.")
        return 1

    out_path = os.path.join(stage, "index.json")
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(index, f, indent=2)
    print("[merge-index] Unified stats:", json.dumps(index["stats"], indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
