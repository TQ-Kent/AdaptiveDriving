#!/bin/sh
# Runs one AI race in the open editor: wait idle, play, start, confirm running, wait for results, stop. Run from the Unity project dir.
L="Logs/race_log.txt"
idle() { unity command editor status 2>/dev/null | grep -q "compiling: false" && unity command editor status 2>/dev/null | grep -q "domainReloadInProgress: false"; }
waitidle() { n=0; for i in $(seq 1 90); do if idle; then n=$((n+1)); [ $n -ge 3 ] && return 0; else n=0; fi; sleep 2; done; return 1; }
before=$(stat -c %Y "$L" 2>/dev/null || echo 0)
unity command script recompile >/dev/null 2>&1
sleep 3
waitidle || { echo "EDITOR NOT IDLE"; exit 1; }
unity command script recompile_status 2>&1 | grep -q "failed: true" && { echo "COMPILE FAILED"; unity command script recompile_status; exit 1; }
unity command editor.playmode start >/dev/null
for i in $(seq 1 40); do r=$(unity command script eval "return UnityEditor.EditorApplication.isPlaying && UnityEngine.Object.FindAnyObjectByType<F1Racing.Race.RaceManager>() != null;" 2>/dev/null | tail -1); [ "$r" = "true" ] && break; sleep 2; done
[ "$r" = "true" ] || { echo "PLAY MODE DID NOT START"; exit 1; }
if [ -n "$1" ]; then # optional tactical mode (TacticalVariant name), applied by reloading the scene like the menu button
  unity command script eval "F1Racing.Race.RaceSettings.TacticalMode = F1Racing.AI.Driving.TacticalVariant.$1; F1Racing.UI.GameModeManager.ReloadScene(); return \"mode $1\";" 2>&1 | tail -1
  sleep 4
fi
sleep 2
echo "$(unity command script eval "UnityEngine.Object.FindAnyObjectByType<F1Racing.Race.RaceManager>().StartCountdown(); return \"started\";" 2>&1 | tail -1)"
start=$(date +%s)
until [ $(stat -c %Y "$L") -gt "$before" ] && grep -q "track learning: saved" "$L"; do
  sleep 10
  p=$(unity command script eval "return UnityEditor.EditorApplication.isPlaying;" 2>/dev/null | tail -1)
  [ "$p" = "false" ] && { echo "PLAY MODE ENDED BEFORE THE RACE FINISHED"; exit 1; }
  [ $(( $(date +%s) - start )) -gt 600 ] && ! grep -q "track learning: saved" "$L" && { echo "TIMEOUT"; unity command editor.playmode stop; exit 1; }
done
unity command editor.playmode stop >/dev/null
sleep 3
echo "playing after stop: $(unity command script eval 'return UnityEditor.EditorApplication.isPlaying;' 2>/dev/null | tail -1)"
echo "race done in $(( $(date +%s) - start )) s"
