#!/usr/bin/env python3
"""Merge batched EmoteExtractor animation, sound, and UE metadata JSON files into index.json + group_emotes.json."""

from __future__ import annotations

import argparse
import glob
import json
import os
import re
from datetime import datetime, timezone

GROUP_TAGS = {
    "Cosmetics.UserFacingFlags.Emote.Group",
    "Cosmetics.UserFacingFlags.Synced",
    "Cosmetics.EmoteFlags.FollowerEmote",
    "Cosmetics.EmoteFlags.LeaderEmote",
    "Cosmetics.EmoteType.AdHocSquad.Join",
    "Cosmetics.EmoteType.AdHocSquad.Sync",
    "Cosmetics.EmoteType.AdHocSquad.Leave",
}

ROLE_SUFFIX_RE = re.compile(r"(_Sync|_Follower|_Joiner\d*|_Leader|_Owned)+$", re.IGNORECASE)


def load_json(path: str):
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def build_group_emotes_manifest(index: dict) -> dict:
    emotes = index.get("emotes", [])
    by_id = {e["Id"].lower(): e for e in emotes}

    # Collect explicit links from UE properties
    referenced_children: set[str] = set()
    group_entries: list[dict] = []

    for e in emotes:
        meta = e.get("Metadata") or {}
        for field in (
            "GroupEmoteToStartLeader",
            "GroupEmoteToStartFollower",
            "GroupEmoteToStartLeaderIfBothOwn",
            "GroupEmoteToStartFollowerIfBothOwn",
            "GroupEmoteToStartLeaderAdHoc",
            "GroupEmoteToStartFollowerAdHoc",
        ):
            ref = meta.get(field)
            if ref:
                referenced_children.add(ref.lower())

    # Index suffix companions by base ID
    companions_by_base: dict[str, list[str]] = {}
    for e in emotes:
        eid = e["Id"]
        if ROLE_SUFFIX_RE.search(eid):
            base = ROLE_SUFFIX_RE.sub("", eid).lower()
            companions_by_base.setdefault(base, []).append(eid)

    for e in emotes:
        eid = e["Id"]
        eid_l = eid.lower()
        tags = set(e.get("Tags") or [])
        meta = e.get("Metadata") or {}

        signals: list[str] = []
        if meta.get("IsGroupEmote"):
            signals.append("ue:bGroupEmote")
        if meta.get("IsGroupAnimationSync"):
            signals.append("ue:bGroupAnimationSync")
        for field in (
            "GroupEmoteToStartLeader",
            "GroupEmoteToStartFollower",
            "GroupEmoteToStartLeaderIfBothOwn",
            "GroupEmoteToStartFollowerIfBothOwn",
            "GroupEmoteToStartLeaderAdHoc",
            "GroupEmoteToStartFollowerAdHoc",
        ):
            if meta.get(field):
                signals.append(f"ue:{field}")

        matched_tags = sorted(GROUP_TAGS.intersection(tags))
        for t in matched_tags:
            signals.append(f"tag:{t}")

        if eid_l in referenced_children:
            signals.append("linked:childOfGroupEmote")

        is_role_companion = bool(ROLE_SUFFIX_RE.search(eid))
        if is_role_companion:
            signals.append("id:roleSuffix")

        suffix_companions = sorted(companions_by_base.get(eid_l, []), key=str.lower)
        if suffix_companions:
            signals.append("id:hasRoleCompanions")

        if not signals:
            continue

        # Collect linked role IDs (explicit UE links + suffix companions)
        linked_roles: dict[str, str] = {}
        for key, field in (
            ("leader", "GroupEmoteToStartLeader"),
            ("follower", "GroupEmoteToStartFollower"),
            ("leaderIfBothOwn", "GroupEmoteToStartLeaderIfBothOwn"),
            ("followerIfBothOwn", "GroupEmoteToStartFollowerIfBothOwn"),
            ("leaderAdHoc", "GroupEmoteToStartLeaderAdHoc"),
            ("followerAdHoc", "GroupEmoteToStartFollowerAdHoc"),
        ):
            val = meta.get(field)
            if val:
                linked_roles[key] = val

        # Determine role classification
        role = "primary"
        if "Cosmetics.EmoteFlags.FollowerEmote" in tags or re.search(r"(_Follower|_Joiner\d*)$", eid, re.IGNORECASE):
            role = "follower_or_joiner"
        elif "Cosmetics.EmoteFlags.LeaderEmote" in tags or re.search(r"_Leader$", eid, re.IGNORECASE):
            role = "leader"
        elif is_role_companion:
            role = "companion"
        elif eid_l in referenced_children and e.get("IsHidden"):
            role = "companion"

        group_entries.append({
            "Id": eid,
            "DisplayName": e.get("DisplayName", eid),
            "Description": e.get("Description", ""),
            "Role": role,
            "IsHidden": e.get("IsHidden", False),
            "DetectionSignals": signals,
            "IsGroupEmote": bool(meta.get("IsGroupEmote")),
            "IsGroupAnimationSync": bool(meta.get("IsGroupAnimationSync")),
            "GroupSyncAnimOffset": meta.get("GroupSyncAnimOffset", 0.0),
            "GroupEmotePositionOffset": meta.get("GroupEmotePositionOffset"),
            "GroupEmotePositionOffsetTolerance": meta.get("GroupEmotePositionOffsetTolerance", 0.0),
            "GroupEmoteFollowDistance": meta.get("GroupEmoteFollowDistance", 0.0),
            "LockGroupEmoteLeaderRotation": bool(meta.get("LockGroupEmoteLeaderRotation")),
            "GroupEmoteLeaderRotationYawOffset": meta.get("GroupEmoteLeaderRotationYawOffset", 0.0),
            "GroupEmoteFollowerRotationYawOffset": meta.get("GroupEmoteFollowerRotationYawOffset", 0.0),
            "IsMovingEmote": bool(meta.get("IsMovingEmote")),
            "WalkForwardSpeed": meta.get("WalkForwardSpeed", 0.0),
            "CustomDanceAbility": meta.get("CustomDanceAbility"),
            "LinkedRoles": linked_roles,
            "CompanionIds": suffix_companions,
            "VariantCount": len(e.get("Variants", [])),
            "Variants": [
                {
                    "Label": v.get("Label"),
                    "SkeletonPath": v.get("SkeletonPath"),
                    "PsaPaths": [s.get("PsaPath") for s in v.get("Sections", []) if s.get("PsaPath")],
                    "OggPaths": [s.get("OggPath") for s in v.get("Sounds", []) if s.get("OggPath")],
                }
                for v in e.get("Variants", [])
            ],
        })

    primary_entries = [g for g in group_entries if g["Role"] == "primary"]
    return {
        "fortniteVersion": index.get("fortniteVersion"),
        "manifestVersion": index.get("manifestVersion"),
        "generatedAtUtc": datetime.now(timezone.utc).isoformat(),
        "stats": {
            "totalGroupEntries": len(group_entries),
            "primaryGroupEmotes": len(primary_entries),
            "companionOrRoleEntries": len(group_entries) - len(primary_entries),
            "withUeGroupEmoteFlag": sum(1 for g in group_entries if g["IsGroupEmote"]),
            "withUeGroupSyncFlag": sum(1 for g in group_entries if g["IsGroupAnimationSync"]),
            "withExplicitPositionOffset": sum(1 for g in group_entries if g["GroupEmotePositionOffset"] is not None),
            "withExplicitLinkedRoles": sum(1 for g in group_entries if g["LinkedRoles"]),
        },
        "groupEmotes": group_entries,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Merge batched EmoteExtractor JSON outputs.")
    parser.add_argument("--dir", required=True, help="Directory containing index.b*.json / sounds_index.s*.json / metadata*.json")
    args = parser.parse_args()
    stage = os.path.abspath(args.dir)

    anim_files = sorted(glob.glob(os.path.join(stage, "index.b*.json")))
    sound_files = sorted(glob.glob(os.path.join(stage, "sounds_index.s*.json")))
    meta_files = sorted(glob.glob(os.path.join(stage, "metadata*.json")))
    props_files = sorted(glob.glob(os.path.join(stage, "props_meta*.json")))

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

    if meta_files and index is not None:
        meta_map: dict[str, dict] = {}
        for path in meta_files:
            md = load_json(path)
            for e in md.get("emotes", []):
                meta_map[e["Id"].lower()] = e.get("Metadata") or {}

        attached = 0
        moving_count = 0
        for emote in index["emotes"]:
            m = meta_map.get(emote["Id"].lower())
            if m is not None:
                emote["Metadata"] = m
                attached += 1
                if m.get("IsMovingEmote"):
                    moving_count += 1
        index["stats"]["emotesWithDanceMetadata"] = attached
        index["stats"]["movingEmotesCount"] = moving_count

    if props_files and index is not None:
        props_map: dict[str, dict] = {}
        props_errors: list[dict] = []
        for path in props_files:
            pd = load_json(path)
            for e in pd.get("emotes", []):
                props_map[e["Id"].lower()] = e
            err_path = path.replace("props_meta", "props_errors", 1)
            if os.path.exists(err_path):
                props_errors.extend(load_json(err_path))

        seen_pe: set[tuple] = set()
        dedup_prop_errors = []
        for e in sorted(props_errors, key=lambda x: (x["EmoteId"].lower(), x["Stage"])):
            k = (e["EmoteId"].lower(), e["Stage"], e["ObjectPath"])
            if k not in seen_pe:
                seen_pe.add(k)
                dedup_prop_errors.append(e)

        unique_prop_glb: set[str] = set()
        unique_prop_psk: set[str] = set()
        unique_prop_psa: set[str] = set()
        emotes_with_props = 0
        looping_count = 0
        intro_then_loop_count = 0
        continuous_loop_count = 0
        one_shot_count = 0

        for emote in index["emotes"]:
            pe = props_map.get(emote["Id"].lower())
            if pe is None:
                continue
            ext = pe.get("ExtendedMeta") or {}
            emote["Loops"] = bool(ext.get("Loops"))
            emote["LoopType"] = ext.get("LoopType", "one_shot")
            emote["TotalDurationSeconds"] = ext.get("TotalDurationSeconds", 0.0)
            emote["IntroDurationSeconds"] = ext.get("IntroDurationSeconds", 0.0)
            emote["LoopDurationSeconds"] = ext.get("LoopDurationSeconds", 0.0)
            emote["HasIntro"] = bool(ext.get("HasIntro"))
            emote["HasOutro"] = bool(ext.get("HasOutro"))
            emote["HasProps"] = bool(ext.get("HasProps"))
            emote["PropCount"] = int(ext.get("PropCount", 0))
            emote["Rarity"] = ext.get("Rarity")
            emote["Series"] = ext.get("Series")
            emote["Season"] = ext.get("Season")
            emote["SetTag"] = ext.get("SetTag")
            emote["Source"] = ext.get("Source")
            emote["ExtendedMetadata"] = ext

            if emote["HasProps"]:
                emotes_with_props += 1
            if emote["Loops"]:
                looping_count += 1
                if emote["LoopType"] == "intro_then_loop":
                    intro_then_loop_count += 1
                else:
                    continuous_loop_count += 1
            elif emote.get("Variants"):
                one_shot_count += 1

            pv_map = {k.lower(): v for k, v in (pe.get("Variants") or {}).items()}
            for var in emote.get("Variants", []):
                vm = pv_map.get(var["Label"].lower())
                if vm is None:
                    continue
                var["Loops"] = bool(vm.get("Loops"))
                var["LoopType"] = vm.get("LoopType", "one_shot")
                var["MontageLengthSeconds"] = vm.get("MontageLengthSeconds", 0.0)
                var["IntroDurationSeconds"] = vm.get("IntroDurationSeconds", 0.0)
                var["LoopDurationSeconds"] = vm.get("LoopDurationSeconds", 0.0)
                var["HasIntro"] = bool(vm.get("HasIntro"))
                var["HasOutro"] = bool(vm.get("HasOutro"))
                var["EnableAutoBlendOut"] = bool(vm.get("EnableAutoBlendOut", True))
                var["BlendInTime"] = vm.get("BlendInTime", 0.0)
                var["BlendOutTime"] = vm.get("BlendOutTime", 0.0)
                var["SectionGraph"] = vm.get("SectionGraph", [])
                var["Props"] = vm.get("Props", [])
                for p in var["Props"]:
                    if p.get("GlbPath"):
                        unique_prop_glb.add(p["GlbPath"])
                    if p.get("PskPath"):
                        unique_prop_psk.add(p["PskPath"])
                    for a in p.get("AnimSections", []):
                        if a.get("PsaPath"):
                            unique_prop_psa.add(a["PsaPath"])

        index["format"] = "ActorX (psa + psk) + Ogg Vorbis (ogg) + glTF 2.0 Props (glb)"
        index["stats"]["emotesWithProps"] = emotes_with_props
        index["stats"]["uniquePropGlbFiles"] = len(unique_prop_glb)
        index["stats"]["uniquePropPskFiles"] = len(unique_prop_psk)
        index["stats"]["uniquePropPsaFiles"] = len(unique_prop_psa)
        index["stats"]["loopingEmotes"] = looping_count
        index["stats"]["continuousLoopEmotes"] = continuous_loop_count
        index["stats"]["introThenLoopEmotes"] = intro_then_loop_count
        index["stats"]["oneShotEmotes"] = one_shot_count
        index["stats"]["propErrorCount"] = len(dedup_prop_errors)

        with open(os.path.join(stage, "props_errors.json"), "w", encoding="utf-8") as f:
            json.dump(dedup_prop_errors, f, indent=2)
        index["extractedAtUtc"] = datetime.now(timezone.utc).isoformat()

    if index is None:
        print("[merge-index] No batch index files found.")
        return 1

    group_manifest = build_group_emotes_manifest(index)
    index["stats"]["groupEmotesTotalEntries"] = group_manifest["stats"]["totalGroupEntries"]
    index["stats"]["groupEmotesPrimary"] = group_manifest["stats"]["primaryGroupEmotes"]

    out_path = os.path.join(stage, "index.json")
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(index, f, indent=2)

    group_path = os.path.join(stage, "group_emotes.json")
    with open(group_path, "w", encoding="utf-8") as f:
        json.dump(group_manifest, f, indent=2)

    print("[merge-index] Unified stats:", json.dumps(index["stats"], indent=2))
    print("[merge-index] Group emote stats:", json.dumps(group_manifest["stats"], indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
