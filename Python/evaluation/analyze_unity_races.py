"""Compare real Unity AI-vs-AI & Human-vs-AI races logged under Unity/Logs/encounters_archive/, tactical_encounters.csv, and race_log.txt.

Reports:
  1. Variant summary & side-by-side ActionConditionedTemplate vs ActionConditionedNeural comparison.
  2. Per-maneuver pass / kept_ahead / still_behind / abort / contact / off-track rates.
  3. Observed rival response distribution & grouped abort reasons.
  4. Latest race_log.txt health & FIA steward metrics (resets, track-limit strikes, DRS activations,
     FIA straight weaving & moving-under-braking warnings/penalties, on-track passes, podium & fastest lap).

Usage:
    python evaluation/analyze_unity_races.py [unity_logs_dir]
"""
from __future__ import annotations

import collections
import csv
import os
import re
import sys
from typing import Dict, List, Optional


def load_all_unity_encounters(logs_dir: str) -> List[Dict[str, str]]:
    paths = []
    arch = os.path.join(logs_dir, "encounters_archive")
    if os.path.isdir(arch):
        for fn in sorted(os.listdir(arch)):
            if fn.endswith(".csv"):
                paths.append(os.path.join(arch, fn))
    latest = os.path.join(logs_dir, "tactical_encounters.csv")
    if os.path.exists(latest):
        paths.append(latest)

    seen = set()
    rows = []
    for p in paths:
        with open(p, newline="", encoding="utf-8") as f:
            for r in csv.DictReader(f):
                key = (r.get("encounter_id", ""), r.get("t", ""), r.get("driver_id", ""), r.get("opponent_id", ""))
                if key in seen:
                    continue
                seen.add(key)
                rows.append(r)
    return rows


def _group_abort_reason(reason: str) -> str:
    r = (reason or "").strip()
    if not r:
        return "(none)"
    if r.startswith("forecast turned"):
        return "forecast turned"
    return r


def _compute_group_metrics(rows: List[Dict[str, str]]) -> Dict[str, float]:
    n = len(rows)
    if n == 0:
        return {
            "n": 0,
            "completed": 0,
            "passed": 0,
            "kept_ahead": 0,
            "still_behind": 0,
            "aborted": 0,
            "contacts": 0,
            "off_track": 0,
            "safety_override": 0,
            "used_neural": 0,
            "used_fallback": 0,
            "non_holdline_resp": 0,
            "avg_support": 0.0,
            "avg_pred_margin_s": 0.0,
            "avg_pred_risk": 0.0,
        }

    aborted = sum(r.get("aborted") == "1" for r in rows)
    passed = sum(r.get("outcome") == "passed" for r in rows)
    kept = sum(r.get("outcome") == "kept_ahead" for r in rows)
    still_behind = sum(r.get("outcome") == "still_behind" for r in rows)
    contacts = sum(r.get("had_contact") == "1" for r in rows)
    off = sum(r.get("had_off_track") == "1" for r in rows)
    ovrd = sum(float(r.get("safety_override_s", "0") or 0.0) > 0.0 for r in rows)
    used_neural = sum(r.get("used_neural") == "1" for r in rows)
    used_fallback = sum(r.get("used_fallback") == "1" for r in rows)
    non_hold = sum(r.get("observed_response", "HoldLine") != "HoldLine" for r in rows)
    avg_supp = sum(int(r.get("style_support", "0") or 0) for r in rows) / n
    avg_margin = sum(float(r.get("pred_margin_s", "0") or 0.0) for r in rows) / n
    avg_risk = sum(float(r.get("pred_risk", "0") or 0.0) for r in rows) / n
    return {
        "n": n,
        "completed": n - aborted,
        "passed": passed,
        "kept_ahead": kept,
        "still_behind": still_behind,
        "aborted": aborted,
        "contacts": contacts,
        "off_track": off,
        "safety_override": ovrd,
        "used_neural": used_neural,
        "used_fallback": used_fallback,
        "non_holdline_resp": non_hold,
        "avg_support": avg_supp,
        "avg_pred_margin_s": avg_margin,
        "avg_pred_risk": avg_risk,
    }


def parse_race_log_health(race_log_path: str) -> Optional[Dict]:
    """Parses Unity/Logs/race_log.txt into structured race health & FIA steward metrics."""
    if not race_log_path or not os.path.exists(race_log_path):
        return None

    with open(race_log_path, encoding="utf-8", errors="replace") as f:
        lines = [line.rstrip("\r\n") for line in f]

    # Use the latest race block if multiple races were appended
    settings_indices = [i for i, l in enumerate(lines) if "race settings locked:" in l]
    if settings_indices:
        lines = lines[settings_indices[-1]:]

    settings_line = ""
    resets = 0
    reset_reasons: collections.Counter[str] = collections.Counter()
    track_limit_strikes = 0
    track_limit_bw = 0
    track_limit_penalties = 0
    deleted_laps = 0
    drs_activations = 0
    drs_by_zone: collections.Counter[str] = collections.Counter()
    weaving_bw = 0
    weaving_pen = 0
    mub_bw = 0
    mub_pen = 0
    on_track_passes = 0
    yellow_flags = 0
    finishers = 0
    podium: List[str] = []
    fastest_lap_line = ""

    re_reset = re.compile(r"\breset\s*\(([^)]+)\)", re.IGNORECASE)
    re_drs_zone = re.compile(r"DRS enabled\s*\(zone\s*(\d+)", re.IGNORECASE)
    re_standings = re.compile(r"\s+(P[123]\s+.+)$")

    for line in lines:
        if "race settings locked:" in line:
            settings_line = line.split("race settings locked:", 1)[1].strip()
            continue

        m_res = re_reset.search(line)
        if m_res and "steward:" not in line and "encounter " not in line:
            resets += 1
            reset_reasons[m_res.group(1).strip()] += 1
            continue

        if "DRS enabled" in line:
            drs_activations += 1
            mz = re_drs_zone.search(line)
            if mz:
                drs_by_zone[f"zone_{mz.group(1)}"] += 1
            continue

        if "steward:" in line:
            msg = line.split("steward:", 1)[1].strip()
            if "Track limits" in msg:
                track_limit_strikes += 1
                if "BLACK AND WHITE" in msg:
                    track_limit_bw += 1
                elif "+5 s" in msg or "+10 s" in msg or "penalty" in msg.lower():
                    track_limit_penalties += 1
            elif "Weaving" in msg:
                if "BLACK AND WHITE" in msg:
                    weaving_bw += 1
                else:
                    weaving_pen += 1
            elif "Moving under braking" in msg:
                if "BLACK AND WHITE" in msg:
                    mub_bw += 1
                else:
                    mub_pen += 1
            continue

        if "(deleted: track limits)" in line:
            deleted_laps += 1
            continue

        if " passes " in line and " at lap " in line:
            on_track_passes += 1
            continue

        if "track flag: Yellow" in line:
            yellow_flags += 1
            continue

        if " finished: " in line:
            finishers += 1
            continue

        if " FASTEST " in line:
            fastest_lap_line = line.strip()

        mp = re_standings.search(line)
        if mp and " laps " in line and len(podium) < 3:
            podium.append(mp.group(1).strip())

    return {
        "race_log_path": race_log_path,
        "settings": settings_line,
        "resets": resets,
        "reset_reasons": dict(reset_reasons),
        "track_limit_strikes": track_limit_strikes,
        "track_limit_warnings": track_limit_bw,
        "track_limit_penalties": track_limit_penalties,
        "deleted_laps": deleted_laps,
        "drs_activations": drs_activations,
        "drs_by_zone": dict(sorted(drs_by_zone.items())),
        "fia_weaving_warnings": weaving_bw,
        "fia_weaving_penalties": weaving_pen,
        "fia_weaving_total": weaving_bw + weaving_pen,
        "fia_moving_under_braking_warnings": mub_bw,
        "fia_moving_under_braking_penalties": mub_pen,
        "fia_moving_under_braking_total": mub_bw + mub_pen,
        "on_track_passes": on_track_passes,
        "yellow_flags": yellow_flags,
        "finishers": finishers,
        "podium": podium,
        "fastest_lap_line": fastest_lap_line,
    }


def _pct(num: float, den: float) -> str:
    return f"{(100.0 * num / den):5.1f}%" if den > 0 else "  n/a "


def summarize(logs_dir: str) -> Dict:
    rows = load_all_unity_encounters(logs_dir)
    health = parse_race_log_health(os.path.join(logs_dir, "race_log.txt"))

    if not rows:
        print(f"No Unity tactical encounter rows found in {logs_dir}.")
    else:
        by_variant: Dict[str, List[Dict[str, str]]] = collections.defaultdict(list)
        by_maneuver: Dict[str, List[Dict[str, str]]] = collections.defaultdict(list)
        for r in rows:
            by_variant[r.get("variant", "Unknown")].append(r)
            by_maneuver[r.get("proposed_maneuver") or r.get("executed_maneuver", "Unknown")].append(r)

        print(f"=== Real Unity Tactical Encounters ({len(rows)} unique rows) ===\n")
        print(
            f"{'Variant':<26} {'N':>5} {'Comp%':>6} {'Pass%':>6} {'Kept':>5} {'StlBh%':>7} "
            f"{'Abrt%':>6} {'Cont%':>6} {'OffT%':>6} {'Ovrd>0':>6} {'AvgSup':>6}"
        )
        print("-" * 100)
        variant_stats: Dict[str, Dict[str, float]] = {}
        for var, rs in sorted(by_variant.items()):
            m = _compute_group_metrics(rs)
            variant_stats[var] = m
            n = m["n"]
            print(
                f"{var:<26} {n:5d} {_pct(m['completed'], n):>6} {_pct(m['passed'], n):>6} "
                f"{m['kept_ahead']:5d} {_pct(m['still_behind'], n):>7} {_pct(m['aborted'], n):>6} "
                f"{_pct(m['contacts'], n):>6} {_pct(m['off_track'], n):>6} {m['safety_override']:6d} {m['avg_support']:6.2f}"
            )

        # Clean side-by-side Template vs Neural comparison
        t_m = variant_stats.get("ActionConditionedTemplate", _compute_group_metrics([]))
        n_m = variant_stats.get("ActionConditionedNeural", _compute_group_metrics([]))
        print("\n=== Side-by-Side Comparison: ActionConditionedTemplate vs ActionConditionedNeural ===")
        print(f"{'Metric':<30} {'Template':>16} {'Neural':>16} {'Delta (N - T)':>16}")
        print("-" * 82)

        def _fmt_rate(m: Dict[str, float], key: str) -> str:
            return f"{100.0 * m[key] / m['n']:.2f}%" if m["n"] > 0 else "n/a"

        def _fmt_delta_pp(m_n: Dict[str, float], m_t: Dict[str, float], key: str) -> str:
            if m_n["n"] == 0 or m_t["n"] == 0:
                return "pending"
            d = 100.0 * (m_n[key] / m_n["n"] - m_t[key] / m_t["n"])
            return f"{d:+.2f} pp"

        comp_rows = [
            ("Encounters (N)", f"{t_m['n']}", f"{n_m['n']}", f"{n_m['n'] - t_m['n']:+d}" if n_m["n"] and t_m["n"] else "pending"),
            ("Completion Rate", _fmt_rate(t_m, "completed"), _fmt_rate(n_m, "completed"), _fmt_delta_pp(n_m, t_m, "completed")),
            ("Pass Rate", _fmt_rate(t_m, "passed"), _fmt_rate(n_m, "passed"), _fmt_delta_pp(n_m, t_m, "passed")),
            ("Still-Behind Rate", _fmt_rate(t_m, "still_behind"), _fmt_rate(n_m, "still_behind"), _fmt_delta_pp(n_m, t_m, "still_behind")),
            ("Abort Rate", _fmt_rate(t_m, "aborted"), _fmt_rate(n_m, "aborted"), _fmt_delta_pp(n_m, t_m, "aborted")),
            ("Contact Rate", _fmt_rate(t_m, "contacts"), _fmt_rate(n_m, "contacts"), _fmt_delta_pp(n_m, t_m, "contacts")),
            ("Off-Track Rate", _fmt_rate(t_m, "off_track"), _fmt_rate(n_m, "off_track"), _fmt_delta_pp(n_m, t_m, "off_track")),
            ("Safety Override Rate", _fmt_rate(t_m, "safety_override"), _fmt_rate(n_m, "safety_override"), _fmt_delta_pp(n_m, t_m, "safety_override")),
            ("Non-HoldLine Rival Rate", _fmt_rate(t_m, "non_holdline_resp"), _fmt_rate(n_m, "non_holdline_resp"), _fmt_delta_pp(n_m, t_m, "non_holdline_resp")),
            ("Neural Fallback Rate", _fmt_rate(t_m, "used_fallback"), _fmt_rate(n_m, "used_fallback"), _fmt_delta_pp(n_m, t_m, "used_fallback")),
            (
                "Avg Pred Margin (s)",
                f"{t_m['avg_pred_margin_s']:+.3f}" if t_m["n"] else "n/a",
                f"{n_m['avg_pred_margin_s']:+.3f}" if n_m["n"] else "n/a",
                f"{n_m['avg_pred_margin_s'] - t_m['avg_pred_margin_s']:+.3f}s" if n_m["n"] and t_m["n"] else "pending",
            ),
            (
                "Avg Pred Risk",
                f"{t_m['avg_pred_risk']:.3f}" if t_m["n"] else "n/a",
                f"{n_m['avg_pred_risk']:.3f}" if n_m["n"] else "n/a",
                f"{n_m['avg_pred_risk'] - t_m['avg_pred_risk']:+.3f}" if n_m["n"] and t_m["n"] else "pending",
            ),
        ]
        for label, tv, nv, dv in comp_rows:
            print(f"{label:<30} {tv:>16} {nv:>16} {dv:>16}")
        if n_m["n"] == 0:
            print("  (Note: no ActionConditionedNeural Unity runs archived yet; run Unity TacticalDuelCollector with AlternateTemplateAndNeural.)")

        # Per-maneuver breakdown
        print("\n=== Per-Maneuver Outcome Breakdown ===")
        print(
            f"{'Proposed Maneuver':<18} {'N':>5} {'Share':>6} {'Pass%':>6} {'Kept%':>6} "
            f"{'StlBh%':>7} {'Abrt%':>6} {'Cont%':>6} {'OffT%':>6} {'NonHL%':>7}"
        )
        print("-" * 86)
        maneuver_stats: Dict[str, Dict[str, float]] = {}
        for man, rs in sorted(by_maneuver.items(), key=lambda kv: -len(kv[1])):
            m = _compute_group_metrics(rs)
            maneuver_stats[man] = m
            n = m["n"]
            print(
                f"{man:<18} {n:5d} {_pct(n, len(rows)):>6} {_pct(m['passed'], n):>6} {_pct(m['kept_ahead'], n):>6} "
                f"{_pct(m['still_behind'], n):>7} {_pct(m['aborted'], n):>6} {_pct(m['contacts'], n):>6} "
                f"{_pct(m['off_track'], n):>6} {_pct(m['non_holdline_resp'], n):>7}"
            )

        # Observed rival responses & grouped abort reasons
        resp_counts = collections.Counter(r.get("observed_response", "Unknown") for r in rows)
        print("\nObserved rival responses:")
        for resp, cnt in resp_counts.most_common():
            print(f"  {resp:<16} {cnt:5d} ({100.0 * cnt / len(rows):5.2f}%)")

        aborts = collections.Counter(_group_abort_reason(r.get("abort_reason", "")) for r in rows if r.get("aborted") == "1")
        if aborts:
            total_ab = sum(aborts.values())
            print(f"\nGrouped abort reasons ({total_ab} total):")
            for reason, cnt in aborts.most_common():
                print(f"  {reason:<34} {cnt:5d} ({100.0 * cnt / total_ab:5.1f}%)")

    # race_log.txt health metrics
    if health is not None:
        print("\n=== Latest race_log.txt Health & FIA Steward Metrics ===")
        if health["settings"]:
            print(f"  Settings:               {health['settings']}")
        print(f"  Resets:                 {health['resets']}" + (f" {health['reset_reasons']}" if health["reset_reasons"] else " (clean)"))
        print(f"  On-Track Passes:        {health['on_track_passes']}")
        print(f"  DRS Activations:        {health['drs_activations']}" + (f" {health['drs_by_zone']}" if health["drs_by_zone"] else ""))
        print(
            f"  Track-Limit Strikes:    {health['track_limit_strikes']} "
            f"(B&W warnings: {health['track_limit_warnings']}, +5s penalties: {health['track_limit_penalties']}, deleted laps: {health['deleted_laps']})"
        )
        print(
            f"  FIA Straight Weaving:   {health['fia_weaving_total']} total "
            f"(B&W warnings: {health['fia_weaving_warnings']}, +5s penalties: {health['fia_weaving_penalties']})"
        )
        print(
            f"  FIA Moving Under Brake: {health['fia_moving_under_braking_total']} total "
            f"(B&W warnings: {health['fia_moving_under_braking_warnings']}, penalties: {health['fia_moving_under_braking_penalties']})"
        )
        print(f"  Yellow Flags / Finish:  {health['yellow_flags']} yellow flags, {health['finishers']} finishers")
        if health["podium"]:
            print("  Podium:")
            for p_line in health["podium"]:
                print(f"    {p_line}")
        if health["fastest_lap_line"]:
            print(f"  Fastest Lap:            {health['fastest_lap_line']}")
    else:
        print(f"\nNo race_log.txt found in {logs_dir}.")

    return {"total_encounters": len(rows), "race_log_health": health}


if __name__ == "__main__":
    here = os.path.dirname(os.path.abspath(__file__))
    default_logs = os.path.normpath(os.path.join(here, "..", "..", "Unity", "Logs"))
    summarize(sys.argv[1] if len(sys.argv) > 1 else default_logs)
