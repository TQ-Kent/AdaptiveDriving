#!/bin/sh
# Usage: sweep.sh <TrackLayout name> <outfile>. Enters Play mode, loads that circuit with a pace-sweep request, waits for the CSV.
# Leaves the editor's open scene untouched. Run from Unity/.
T="$1"; OUT="$2"; CSV="../Python/calibration/ai_pace_sweep.csv"
unity command editor set_auto_tick --enabled true >/dev/null 2>&1
rm -f "$CSV"
unity command editor.playmode start >/dev/null
for i in $(seq 1 40); do r=$(unity command script eval "return UnityEditor.EditorApplication.isPlaying && UnityEngine.Object.FindAnyObjectByType<F1Racing.Race.RaceManager>() != null;" 2>/dev/null | tail -1); [ "$r" = "true" ] && break; sleep 2; done
[ "$r" = "true" ] || { echo "PLAY MODE DID NOT START"; exit 1; }
sleep 2
unity command script eval "UnityEditor.SessionState.SetBool(F1Racing.AI.PaceSweep.RequestKey, true); F1Racing.UI.GameModeManager.SelectTrack(F1Racing.Track.TrackLayout.$T); return \"loading $T\";" 2>&1 | tail -1
start=$(date +%s)
until [ -f "$CSV" ]; do
  sleep 15
  p=$(unity command script eval "return UnityEditor.EditorApplication.isPlaying;" 2>/dev/null | tail -1)
  [ "$p" = "false" ] && { echo "PLAY MODE ENDED"; break; }
  [ $(( $(date +%s) - start )) -gt 1800 ] && { echo TIMEOUT; break; }
done
sleep 2
unity command editor.playmode stop >/dev/null 2>&1
sleep 5
cp "$CSV" "$OUT" 2>/dev/null
echo "sweep $T done in $(( $(date +%s) - start )) s, rows $(wc -l < "$OUT")"
