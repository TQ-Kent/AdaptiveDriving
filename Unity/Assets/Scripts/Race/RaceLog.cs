using System.Globalization;
using System.IO;
using System.Text;
using F1Racing.AI.Driving;
using UnityEngine;

namespace F1Racing.Race
{
    /// <summary>
    /// Local debug log for checking AI behaviour after a race: Logs/race_log.txt (events), Logs/ai_telemetry.csv
    /// (AI samples), Logs/player_input.csv (human 20 Hz), and Logs/tactical_encounters.csv (v1.2 structured encounters
    /// from AI-vs-AI and human-vs-AI races for Phase 4 neural training and Phase 6 evaluation).
    /// Lines are buffered and written by <see cref="Flush"/> from Update, never from the physics step.
    /// </summary>
    public sealed class RaceLog
    {
        public const string TelemetryHeader = "t,car,lap,lap_dist_m,speed_ms,target_ms,throttle,brake,steer,offset_m,side,gap_s,lat_m,aim_m,slip_deg,event";
        /// <summary>Human driving at 20 Hz, for finding patterns the AI can learn (Python/evaluation/analyze_player.py).</summary>
        public const string PlayerInputHeader = "t,car,lap,lap_dist_m,lateral_m,speed_ms,steer,throttle,brake,handbrake,drs,gear,yaw_rate_dps,slip_deg,on_track";
        public const string EncountersHeader =
            "encounter_id,t,track_id,driver_version,driver_id,opponent_id,variant,lap,spline_m,opponent_is_ahead,gap_m," +
            "self_speed_ms,opp_speed_ms,closing_ms,self_side,opp_side,corner_side,brake_in_m,curvature,traffic_count," +
            "style_support,style_p_hold,style_p_defend,style_p_late,style_p_switchback,style_p_yield," +
            "proposed_maneuver,executed_maneuver,target_side,late_braking,pred_margin_s,pred_risk,used_neural,used_fallback," +
            "observed_response,safety_override_s,had_contact,had_off_track,aborted,abort_reason,outcome";

        private readonly StringBuilder _events = new StringBuilder(), _telemetry = new StringBuilder(), _input = new StringBuilder(), _encounters = new StringBuilder();
        private readonly string _eventsPath, _telemetryPath, _inputPath, _encountersPath, _archiveEncounterPath;
        private bool _archiveHeaderWritten;

        public RaceLog()
        {
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs"));
            string archiveDir = Path.Combine(dir, "encounters_archive");
            _eventsPath = Path.Combine(dir, "race_log.txt");
            _telemetryPath = Path.Combine(dir, "ai_telemetry.csv");
            _inputPath = Path.Combine(dir, "player_input.csv");
            _encountersPath = Path.Combine(dir, "tactical_encounters.csv");
            _archiveEncounterPath = Path.Combine(archiveDir, $"tactical_encounters_{System.DateTime.UtcNow:yyyyMMdd_HHmmss}.csv");
            try
            {
                Directory.CreateDirectory(dir);
                Directory.CreateDirectory(archiveDir);
                File.WriteAllText(_eventsPath, "");
                File.WriteAllText(_telemetryPath, TelemetryHeader + "\n");
                File.WriteAllText(_inputPath, PlayerInputHeader + "\n");
                File.WriteAllText(_encountersPath, EncountersHeader + "\n");
            }
            catch (IOException e) { Debug.LogWarning("[RaceLog] cannot write logs: " + e.Message); }
        }

        public void Event(string line)
        {
            _events.Append(Time.timeAsDouble.ToString("F2", CultureInfo.InvariantCulture)).Append("  ").Append(line).Append('\n');
            Debug.Log("[Race] " + line);
        }

        /// <summary>One AI sample. lat_m: car right of the centre line (m); aim_m: where it meant to be (racing line + lane offset). Invariant culture so the CSV parses the same on every machine.</summary>
        public void Telemetry(string car, int lap, float lapDist, float speed, float target, float throttle, float brake,
                              float steer, float offset, float side, float gapS, string evt, float latM = float.NaN, float aimM = float.NaN, float slipDeg = float.NaN)
        {
            var c = CultureInfo.InvariantCulture;
            _telemetry.Append(Time.timeAsDouble.ToString("F2", c)).Append(',').Append(car).Append(',').Append(lap).Append(',')
                .Append(lapDist.ToString("F1", c)).Append(',').Append(speed.ToString("F2", c)).Append(',')
                .Append(float.IsInfinity(target) ? "" : target.ToString("F2", c)).Append(',').Append(throttle.ToString("F2", c)).Append(',')
                .Append(brake.ToString("F2", c)).Append(',').Append(steer.ToString("F2", c)).Append(',')
                .Append(offset.ToString("F2", c)).Append(',').Append(side.ToString("F0", c)).Append(',')
                .Append(float.IsInfinity(gapS) ? "" : gapS.ToString("F2", c)).Append(',')
                .Append(float.IsNaN(latM) ? "" : latM.ToString("F2", c)).Append(',').Append(float.IsNaN(aimM) ? "" : aimM.ToString("F2", c)).Append(',')
                .Append(float.IsNaN(slipDeg) ? "" : slipDeg.ToString("F1", c)).Append(',').Append(evt).Append('\n');
        }

        /// <summary>One human sample. lateral_m: + = right of the centre line; slip_deg: angle between heading and travel (drift).</summary>
        public void PlayerInput(string car, int lap, float lapDist, float lateral, float speed, float steer, float throttle, float brake,
                                bool handbrake, bool drs, int gear, float yawRateDps, float slipDeg, bool onTrack)
        {
            var c = CultureInfo.InvariantCulture;
            _input.Append(Time.timeAsDouble.ToString("F3", c)).Append(',').Append(car).Append(',').Append(lap).Append(',')
                .Append(lapDist.ToString("F1", c)).Append(',').Append(lateral.ToString("F2", c)).Append(',')
                .Append(speed.ToString("F2", c)).Append(',').Append(steer.ToString("F2", c)).Append(',')
                .Append(throttle.ToString("F2", c)).Append(',').Append(brake.ToString("F2", c)).Append(',')
                .Append(handbrake ? 1 : 0).Append(',').Append(drs ? 1 : 0).Append(',').Append(gear).Append(',')
                .Append(yawRateDps.ToString("F1", c)).Append(',').Append(slipDeg.ToString("F1", c)).Append(',')
                .Append(onTrack ? 1 : 0).Append('\n');
        }

        /// <summary>Records one completed v1.2 tactical encounter (AI-vs-AI or human-vs-AI) for offline training &amp; evaluation.</summary>
        public void TacticalEncounter(in TacticalEncounterRecord r)
        {
            var c = CultureInfo.InvariantCulture;
            string Safe(string s) => string.IsNullOrEmpty(s) ? "" : s.Replace(',', ';').Replace('\n', ' ');
            _encounters
                .Append(Safe(r.EncounterId)).Append(',')
                .Append(r.TimestampS.ToString("F2", c)).Append(',')
                .Append(Safe(r.TrackId)).Append(',')
                .Append(Safe(r.DriverVersion)).Append(',')
                .Append(Safe(r.DriverId)).Append(',')
                .Append(Safe(r.OpponentId)).Append(',')
                .Append(r.Variant).Append(',')
                .Append(r.Lap).Append(',')
                .Append(r.SplineM.ToString("F1", c)).Append(',')
                .Append(r.OpponentIsAhead ? 1 : 0).Append(',')
                .Append(r.GapM.ToString("F2", c)).Append(',')
                .Append(r.SelfSpeedMs.ToString("F2", c)).Append(',')
                .Append(r.OpponentSpeedMs.ToString("F2", c)).Append(',')
                .Append(r.ClosingSpeedMs.ToString("F2", c)).Append(',')
                .Append(r.SelfSide.ToString("F0", c)).Append(',')
                .Append(r.OpponentSide.ToString("F0", c)).Append(',')
                .Append(r.CornerSide.ToString("F0", c)).Append(',')
                .Append(r.BrakeInM.ToString("F1", c)).Append(',')
                .Append(r.Curvature.ToString("F5", c)).Append(',')
                .Append(r.TrafficCount).Append(',')
                .Append(r.StyleSupport).Append(',')
                .Append(r.StylePHold.ToString("F4", c)).Append(',')
                .Append(r.StylePDefend.ToString("F4", c)).Append(',')
                .Append(r.StylePLateBrake.ToString("F4", c)).Append(',')
                .Append(r.StylePSwitchback.ToString("F4", c)).Append(',')
                .Append(r.StylePYield.ToString("F4", c)).Append(',')
                .Append(r.ProposedManeuver).Append(',')
                .Append(r.ExecutedManeuver).Append(',')
                .Append(r.TargetSide.ToString("F0", c)).Append(',')
                .Append(r.LateBraking ? 1 : 0).Append(',')
                .Append(r.PredictedMarginS.ToString("F3", c)).Append(',')
                .Append(r.PredictedRisk.ToString("F3", c)).Append(',')
                .Append(r.UsedNeuralResponse ? 1 : 0).Append(',')
                .Append(r.UsedFallback ? 1 : 0).Append(',')
                .Append(r.ObservedResponse).Append(',')
                .Append(r.SafetyOverrideS.ToString("F2", c)).Append(',')
                .Append(r.HadContact ? 1 : 0).Append(',')
                .Append(r.HadOffTrack ? 1 : 0).Append(',')
                .Append(r.Aborted ? 1 : 0).Append(',')
                .Append(Safe(r.AbortReason)).Append(',')
                .Append(Safe(r.Outcome)).Append('\n');
        }

        public void Flush()
        {
            try
            {
                if (_events.Length > 0) File.AppendAllText(_eventsPath, _events.ToString());
                if (_telemetry.Length > 0) File.AppendAllText(_telemetryPath, _telemetry.ToString());
                if (_input.Length > 0) File.AppendAllText(_inputPath, _input.ToString());
                if (_encounters.Length > 0)
                {
                    string chunk = _encounters.ToString();
                    File.AppendAllText(_encountersPath, chunk);
                    if (!_archiveHeaderWritten)
                    {
                        File.WriteAllText(_archiveEncounterPath, EncountersHeader + "\n");
                        _archiveHeaderWritten = true;
                    }
                    File.AppendAllText(_archiveEncounterPath, chunk);
                }
            }
            catch (IOException e) { Debug.LogWarning("[RaceLog] write failed: " + e.Message); }
            _events.Clear();
            _telemetry.Clear();
            _input.Clear();
            _encounters.Clear();
        }
    }
}
