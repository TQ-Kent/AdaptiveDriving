using System.Collections.Generic;
using F1Racing.AI.Adaptation;
using F1Racing.AI.Driving;
using F1Racing.AI.Models;
using F1Racing.Policy;
using F1Racing.Race;
using F1Racing.Track;
using F1Racing.Vehicle;
using UnityEditor;
using UnityEngine;

/// <summary>Quick checks for VehicleCommand sanitising and the lap-counting rule. Tools > Run Seam Self-Check.</summary>
public static class SeamSelfCheck
{
    [MenuItem("Tools/Run Seam Self-Check")]
    public static void Run()
    {
        var c = new VehicleCommand { Steer = 3f, Throttle = -2f, Brake = float.NaN }.Sanitized();
        Check(c.Steer == 1f && c.Throttle == 0f && c.Brake == 0f, "Sanitized clamps ranges and zeroes NaN");

        const float L = 1000f;
        var lap = new LapCounter();
        Check(!lap.Step(990f, L) && !lap.Step(5f, L), "race-start crossing without halfway does not count");

        lap = new LapCounter();
        int laps = 0;
        for (float d = 0f; d < L; d += 10f) if (lap.Step(d, L)) laps++;
        if (lap.Step(5f, L)) laps++;
        Check(laps == 1, "full forward lap counts once");

        laps = 0;
        foreach (float d in new[] { 995f, 5f, 990f, 3f }) if (lap.Step(d, L)) laps++;
        Check(laps == 0, "rocking back and forth over the line does not count");

        // Handling helpers
        float prev = 99f;
        for (float v = 5f; v <= 95f; v += 5f)
        {
            float lim = F1CarController.GripSteerLimitDeg(v, 3f, 20f + v * 0.3f, 5f, 3.8f, 24f);
            Check(lim >= 3.8f && lim <= 24f && lim <= prev + 1e-4f, "steer limit in bounds and non-increasing with speed");
            prev = lim;
        }
        Check(F1CarController.GripSteerLimitDeg(0f, 3f, 20f, 5f, 3.8f, 24f) == 24f, "steer limit at standstill is full lock");

        float s = 0f;
        for (int i = 0; i < 100; i++) s = F1CarController.ShapeSteerInput(s, 1f, 3f, 5f, 0.02f);
        Check(Mathf.Approximately(s, 1f), "held key ramps to full steer");
        Check(F1CarController.ShapeSteerInput(s, -1f, 3f, 5f, 0.02f) < 0f, "reversing key flips through centre immediately");
        for (int i = 0; i < 100; i++) s = F1CarController.ShapeSteerInput(s, 0f, 3f, 5f, 0.02f);
        Check(s == 0f, "released key returns to centre");

        Check(F1CarController.TargetYawRate(0f, 10f, 3f) == 0f && F1CarController.TargetYawRate(30f, 5f, 3f) > 0f,
            "target yaw rate is zero at rest and follows the steer sign");

        // AI driving helpers: a 1 km loop of straight with one 50 m-radius corner.
        const int n = 200;
        var dist = new float[n];
        var curv = new float[n];
        for (int i = 0; i < n; i++) { dist[i] = i * 5f; curv[i] = i >= 100 && i < 120 ? 0.02f : 0f; }
        const float vMax = 90f, brakeDecel = 12f;
        var profile = SpeedProfile.Build(dist, curv, n * 5f, vMax, 15f, 0.004f, brakeDecel);
        bool bounded = true, reachable = true;
        for (int i = 0; i < n; i++)
        {
            float v = profile.Speeds[i], next = profile.Speeds[(i + 1) % n];
            bounded &= v <= vMax;
            reachable &= v * v <= next * next + 2f * brakeDecel * 5f + 1e-2f;
        }
        Check(bounded, "speed profile never exceeds vMax");
        Check(reachable, "speed profile never asks for more than brakeDecel");
        Check(profile.TargetAt(550f) < vMax && profile.TargetAt(100f) == vMax, "corner is slower than the straight");
        // Friction circle (race 24): at the corner limit only the floor share of brakeDecel is left; on the straight before it, all of it.
        // The corner limit starts at point 98 (curvature is the worst over +-2 points).
        float vEntry = profile.Speeds[98], v97 = profile.Speeds[97], v91 = profile.Speeds[91], v90 = profile.Speeds[90];
        Check(Mathf.Abs(v97 * v97 - (vEntry * vEntry + 2f * brakeDecel * SpeedProfile.BrakeFloorShare * 5f)) < 0.1f,
              "braking into a corner at its grip limit uses only the floor share of brakeDecel");
        Check(v90 < vMax && Mathf.Abs(v90 * v90 - (v91 * v91 + 2f * brakeDecel * 5f)) < 0.05f * v90 * v90,
              "braking on the straight before the corner uses (nearly) the full brakeDecel");

        var roster = new[] { new OpponentIdentity("a", 0.04f, 0.5f, Color.white), new OpponentIdentity("b", -0.03f, 0.5f, Color.white),
                             new OpponentIdentity("c", 0.07f, 0.5f, Color.white) };
        OpponentIdentity[] rel = PaceProfileMapper.RelativeToBest(roster, 2);
        Check(rel.Length == 2 && rel[0].skillOffset == 0f && Mathf.Approximately(rel[1].skillOffset, -0.07f) && roster[0].skillOffset == 0.04f,
              "pace spread: the best driver in the race sits at the session difficulty, the others below; the roster is unchanged");
        Check(PaceProfileMapper.Effective(1f, rel[0]) == 1f && PaceProfileMapper.Effective(1f, rel[1]) < 1f, "at Expert only the best driver is at the top");

        var id = new OpponentIdentity("test", 0f, 0.5f, Color.white);
        PaceSettings lo = PaceProfileMapper.Map(0f, id), mid = PaceProfileMapper.Map(0.5f, id), hi = PaceProfileMapper.Map(1f, id);
        Check(lo.gripUtilization < mid.gripUtilization && mid.gripUtilization < hi.gripUtilization
              && lo.brakeDecel < hi.brakeDecel && lo.throttleDemand <= hi.throttleDemand, "pace mapper is monotonic in difficulty");
        Check(PaceProfileMapper.Map(float.NaN, id).gripUtilization == lo.gripUtilization
              && PaceProfileMapper.Map(5f, id).gripUtilization == hi.gripUtilization, "pace mapper clamps NaN and out-of-range input");

        Check(PathFollower.Steer(new Vector3(2f, 0f, 10f), 3f, 20f) > 0f
              && PathFollower.Steer(new Vector3(-2f, 0f, 10f), 3f, 20f) < 0f
              && PathFollower.Steer(new Vector3(0f, 0f, 10f), 3f, 20f) == 0f, "pure pursuit steers toward the target side");

        var reply = new F1Racing.AI.Integration.PythonAIClient.Reply { ok = true, schema = 1, difficulty = float.NaN, uncertainty = 1f, model_version = "x" };
        Check(!F1Racing.AI.Integration.PythonAIClient.IsValid("recommend_difficulty", reply), "AI bridge rejects NaN difficulty");
        reply.difficulty = 0.5f;
        Check(F1Racing.AI.Integration.PythonAIClient.IsValid("recommend_difficulty", reply), "AI bridge accepts a valid proposal");

        // Race order: a car still behind the line on the grid ranks behind one that just crossed it.
        Check(LapCounter.RaceProgress(0, 990f, L, false) < LapCounter.RaceProgress(0, 5f, L, false)
              && LapCounter.RaceProgress(0, 700f, L, true) > LapCounter.RaceProgress(0, 300f, L, true), "race progress: grid car is behind the line");
        Check(RaceStandings.SortKey(true, 2, L, 2000f) < RaceStandings.SortKey(false, 0, L, 2100f), "lead-lap runner passes a lapped finisher");
        var leaderT = new List<float> { 0f, 5f, 10f };
        Check(Mathf.Approximately(RaceStandings.GapSeconds(leaderT, new List<float> { 0.5f, 6.5f }), 1.5f), "gap uses the last shared marker");
        var lapped = new List<float>();
        for (int i = 0; i < RaceStandings.MarkersPerLap + 3; i++) lapped.Add(i);
        Check(RaceStandings.LapsBehind(lapped, leaderT) == 1, "a full lap of markers behind is +1 lap");

        // Tactics. Slot-2 grid case: player ahead-left, AI ahead-right -> both lanes blocked, keep the current lane.
        var tactics = new ScriptedTacticalDriver();
        Check(tactics.Decide(0f, 6f, false, false, -1f, -1f, 0.5f) == -1f, "both lanes blocked: follow in the current lane");
        tactics = new ScriptedTacticalDriver();
        Check(tactics.Decide(0f, 6f, false, true, -1f, 0f, 0.5f) == 1f, "preferred side blocked: take the free one");
        Check(tactics.Decide(0.5f, 6f, true, false, -1f, 1f, 0.5f) != 1f, "chosen lane closes: abort the move");
        tactics = new ScriptedTacticalDriver();
        Check(tactics.Decide(0f, 100f, true, true, 1f, 0f, 0.5f) == 0f, "clear road: centre line");
        tactics.Commit(1f, 10f);
        Check(tactics.Decide(1f, 100f, true, true, 0f, 0f, 0.5f) == 1f, "a committed dive holds its side");
        tactics.Release();
        Check(tactics.Decide(1f, 100f, true, true, 0f, 1f, 0.5f) == 0f, "a released dive backs out to the line (v1.2 abort path)");

        // Recovery: stuck = no race progress (50 ticks/s).
        var recovery = new RecoveryController();
        bool reset = false;
        for (int i = 0; i < 400; i++) reset |= recovery.Tick(0.02f, 0f, 1f, 0f, 8f, 1f, true, out _);
        Check(!reset, "a car waiting 8 s behind traffic is not reset as stuck");
        for (int i = 0; i < 150 && !reset; i++) reset = recovery.Tick(0.02f, 0f, 1f, 0f, 8f, 1f, true, out string why) && why == "stuck";
        Check(reset, "a car blocked by a wreck for 10 s is reset");
        recovery = new RecoveryController();
        reset = false;
        for (int i = 0; i < 500; i++) reset |= recovery.Tick(0.02f, i * 0.2f, 1f, 0f, 8f, 1f, false, out _); // 10 m/s
        Check(!reset, "a slow car that keeps moving along the track is not reset");
        for (int i = 0; i < 200 && !reset; i++) reset = recovery.Tick(0.02f, 100f, 1f, 0f, 8f, 1f, false, out string why) && why == "stuck";
        Check(reset, "a car making no progress in clear road (stopped or circling) is reset as stuck");

        CheckRacingLine();
        CheckSmoothDrivingAndUpgradedScripted();
        CheckTactics();
        CheckActionConditionedTacticsAndStyle();
        CheckPolicyAndAdaptationPipeline();
        CheckNeuralModelsAndParity();
        CheckF1Roster();
        CheckSpeedCap();
        CheckCarPhysics();
        CheckRules();
        CheckTrack();

        // Corner memory: 100 bins of 5 m. Learning at 300 m lowers the approach (260-310 m), floors at MinScale, leaves the rest.
        var corners = new CornerMemory(100, 500f);
        Check(corners.Learn(300f, 0.05f) && Mathf.Approximately(corners.Scale[60], 0.95f) && Mathf.Approximately(corners.Scale[52], 0.95f)
              && corners.Scale[51] == 1f && corners.Scale[63] == 1f, "corner memory lowers the corner and its approach only");
        for (int i = 0; i < 20; i++) corners.Learn(300f, 0.05f);
        Check(Mathf.Approximately(corners.Scale[60], CornerMemory.MinScale) && !corners.Learn(300f, 0.05f), "corner memory stops at its floor");
        for (int i = 0; i < 65; i++) corners.Recover(0.01f);
        Check(corners.Scale[60] == 1f && !corners.Recover(0.01f), "learning recovers lap by lap back to the plan, then stops");
        Check(PathFollower.SteerDemand(new Vector3(8f, 0f, 4f), 3f, 5f) > 1f, "a target beyond full lock reports steer demand above 1 (understeer)");

        // Track-limit guard (white line at 9 m): broke in races 10, 11 and 12, so every case that went wrong is pinned here.
        Check(!AIDriver.AtTrackLimit(4f, 5f, 8f, 75f, 9f), "following a line that sweeps across the track is not a track-limit event");
        Check(AIDriver.AtTrackLimit(8f, 5f, 2f, 75f, 9f) && AIDriver.AtTrackLimit(-8f, -5f, -2f, 75f, 9f), "drifting out past the path near the line triggers (both sides)");
        Check(!AIDriver.AtTrackLimit(9.5f, 5f, -2f, 30f, 9f), "steering back in from the run-off does not trigger (no throttle cut, no cap)");
        Check(!AIDriver.AtTrackLimit(8f, 7.5f, 2f, 75f, 9f), "near the line but on its own path does not trigger");
        Check(!AIDriver.AtTrackLimit(8f, 5f, 2f, 6f, 9f), "below 8 m/s does not trigger");

        // Minimum following gap (race 17 first-chicane pile-up): lift inside it even when not closing, brake when very close.
        var full = new VehicleCommand { Throttle = 1f };
        Check(DrivingSafetyFilter.Apply(full, 50f, 0.2f, 0f).Throttle == 0f, "inside the minimum gap the car lifts even when not closing");
        Check(DrivingSafetyFilter.Apply(full, 50f, 0.05f, 0f).Brake > 0.3f, "very close behind, the car brakes");
        Check(DrivingSafetyFilter.Apply(full, 50f, 0.6f, 0f).Throttle == 1f, "a safe gap and not closing leaves the command alone");
        var drs = new VehicleCommand { Throttle = 1f, Drs = true };
        VehicleCommand tow = DrivingSafetyFilter.Apply(drs, 60f, 0.5f, 3f); // 30 m back closing 3 m/s: 10 s to contact
        Check(tow.Throttle == 1f && tow.Drs, "closing slowly in the tow keeps full throttle and DRS (race 28)");
        Check(DrivingSafetyFilter.Apply(full, 60f, 0.5f, 25f).Throttle <= 0.2f, "1.2 s to contact: the car lifts");
        Check(DrivingSafetyFilter.Apply(full, 60f, 0.4f, 40f).Brake > 0f, "0.6 s to contact: the car brakes");

        // Learned caps (race 23): a share of the corner limit, approach included, floored, lowered by a cap, raised per lap.
        var caps = new CornerMemory(100, 500f);
        Check(caps.CapAt(300f, 0.9f) && caps.Scale[60] == 0.9f && caps.Scale[52] == 0.9f && caps.Scale[51] == 1f,
              "a cap covers the corner and its approach only");
        Check(!caps.CapAt(300f, 0.95f) && caps.CapAt(300f, 0.8f) && caps.Scale[60] == 0.8f && !caps.CapAt(100f, 1.2f), "a cap only ever lowers");
        caps.CapAt(100f, 0.1f);
        Check(caps.Scale[20] == CornerMemory.MinScale, "a cap from a crawling car is floored");
        caps.Recover(0.01f);
        Check(Mathf.Approximately(caps.Scale[60], 0.81f) && caps.Scale[51] == 1f, "caps rise 1% a lap toward the plan; no cap stays none");
        var preload = new CornerMemory(100, 500f);
        preload.Preload(caps.Scale);
        Check(preload.Scale[60] == caps.Scale[60] && preload.Scale[51] == 1f, "caps learned in an earlier race load into a new driver");
        float[] med = TrackLearning.Median(new[] { (IReadOnlyList<float>)new[] { 0.7f, 1f, 0.8f }, new[] { 0.8f, 1f, 1f }, new[] { 0.6f, 0.9f, 1f } });
        Check(med[0] == 0.7f && med[1] == 1f && med[2] == 1f, "saved caps are the per-point median over drivers");

        // Unified convex collision hull + impact stabilizer checks (shared physics for human & AI).
        Mesh hull = F1CarController.BuildChamferedCarHullMesh();
        Check(hull != null && hull.vertexCount == 20 && hull.triangles.Length == 108 && hull.bounds.min.y >= 0.15f && hull.bounds.size.x > 1.8f && hull.bounds.size.z > 4.5f,
              "Unified collision hull is a closed convex vertical-walled prism above road clearance");
        Vector3 hitVel = new Vector3(40f, 12f, 0f);
        Vector3 hitAng = new Vector3(4f, 8f, -5f);
        F1CarController.StabilizeCollisionVelocities(ref hitVel, ref hitAng, sustainedContact: false);
        Check(hitVel.y <= 1.01f && Mathf.Abs(hitAng.y) <= 2.81f && Mathf.Abs(hitAng.x) < 1f && Mathf.Abs(hitAng.z) < 1.1f,
              "Collision stabilizer clamps vertical launch and pitch/roll/yaw spikes");

        // Automated tactical duel collector scheduling checks (e.g. 100 laps = 20 x 5-lap races).
        Check(F1Racing.AI.TacticalDuelCollector.PlanRaceCount(100, 5) == 20
              && F1Racing.AI.TacticalDuelCollector.LapsForRace(100, 97, 5) == 3
              && F1Racing.AI.TacticalDuelCollector.PickDifficultyIndex(0, true, 3) == 1
              && F1Racing.AI.TacticalDuelCollector.PickDifficultyIndex(2, true, 3) == 3
              && F1Racing.AI.TacticalDuelCollector.PickVariant(0, F1Racing.AI.DuelCollectionMode.AlternateTemplateAndNeural) == TacticalVariant.ActionConditionedTemplate
              && F1Racing.AI.TacticalDuelCollector.PickVariant(1, F1Racing.AI.DuelCollectionMode.AlternateTemplateAndNeural) == TacticalVariant.ActionConditionedNeural,
              "TacticalDuelCollector schedules 100-lap batches, difficulty rotation, and mode alternation cleanly");

        // Best lap: deleted laps never count as best, but are shown when there is no valid lap.
        var entry = new F1Racing.Race.RaceEntry();
        entry.LapTimes.AddRange(new[] { 40f, 38f }); entry.LapValid.AddRange(new[] { true, false });
        Check(entry.BestLap == 40f && entry.BestAnyLap == 38f, "best lap ignores deleted laps; best-any includes them");

        Debug.Log("[SeamSelfCheck] all checks passed");
    }

    /// <summary>Rounded square (200 m sides, 20 m-radius corners, 5 m spacing): the line must stay in bounds and open the corners.</summary>
    private static void CheckRacingLine()
    {
        var pts = new System.Collections.Generic.List<Vector2>();
        Vector2[] centres = { new Vector2(200, 20), new Vector2(200, 200), new Vector2(0, 200), new Vector2(0, 20) };
        for (int c = 0; c < 4; c++)
        {
            float a0 = -Mathf.PI / 2f + c * Mathf.PI / 2f;
            Vector2 start = centres[c] + 20f * new Vector2(Mathf.Cos(a0), Mathf.Sin(a0));
            Vector2 dir = new Vector2(-Mathf.Sin(a0), Mathf.Cos(a0));
            for (int k = 0; k < 36; k++) pts.Add(start - dir * (180f - k * 5f)); // straight leading into the corner
            for (int k = 0; k < 6; k++) { float a = a0 + k * (Mathf.PI / 2f) / 6f; pts.Add(centres[c] + 20f * new Vector2(Mathf.Cos(a), Mathf.Sin(a))); }
        }
        int m = pts.Count;
        var centre = pts.ToArray();
        var right = new Vector2[m];
        for (int i = 0; i < m; i++)
        {
            Vector2 t = (centre[(i + 1) % m] - centre[(i - 1 + m) % m]).normalized;
            right[i] = new Vector2(t.y, -t.x); // Cross(up, tangent) in (x, z)
        }
        float[] o = RacingLine.Optimize(centre, right, 6f);
        float maxAbsO = 0f, kCentre = 0f, kLine = 0f;
        foreach (float v in o) maxAbsO = Mathf.Max(maxAbsO, Mathf.Abs(v));
        foreach (float k in RacingLine.CurvaturesOf(centre)) kCentre = Mathf.Max(kCentre, Mathf.Abs(k));
        foreach (float k in RacingLine.CurvaturesOf(RacingLine.Points(centre, right, o))) kLine = Mathf.Max(kLine, Mathf.Abs(k));
        Check(maxAbsO <= 6f + 1e-4f, "racing line stays inside the usable width");
        Check(kLine < 0.8f * kCentre, $"racing line opens the corners (max curvature {kLine:F4} vs centre {kCentre:F4})");
    }

    /// <summary>Smooth PathFollower/PaceController/SpeedProfile interpolation, driver line variation, and upgraded ScriptedTacticalDriver.</summary>
    private static void CheckSmoothDrivingAndUpgradedScripted()
    {
        // 1. SpeedProfile smooth linear interpolation across adjacent samples & wrap-around.
        const float loopLen = 200f;
        var dist = new float[20];
        var straight = new float[20];
        var caps = new float[20];
        for (int i = 0; i < 20; i++) { dist[i] = i * 10f; caps[i] = i == 5 ? 30f : 100f; }
        SpeedProfile sp = SpeedProfile.Build(dist, straight, loopLen, 50f, 15f, 0.002f, 15f, null, caps);
        float v4 = sp.Speeds[4], v5 = sp.Speeds[5];
        Check(Mathf.Abs(sp.TargetAt(45f) - 0.5f * (v4 + v5)) < 1e-3f,
              $"SpeedProfile.TargetAt linearly interpolates midpoint between samples (got {sp.TargetAt(45f):F3} vs {0.5f * (v4 + v5):F3})");
        float vWrap = sp.TargetAt(195f);
        Check(Mathf.Abs(vWrap - 0.5f * (sp.Speeds[19] + sp.Speeds[0])) < 1e-3f,
              "SpeedProfile.TargetAt wraps smoothly across the start/finish line");
        float limMid = sp.LimitAt(45f);
        Check(Mathf.Abs(limMid - 0.5f * (sp.LimitAt(40f) + sp.LimitAt(50f))) < 1e-3f,
              "SpeedProfile.LimitAt linearly interpolates smoothly");

        // 2. PathFollower.SteerSmoothed: excess-only yaw damping (no turn-in overdrive), micro-jitter suppression, slew cap, NaN guard.
        float sBase = PathFollower.SteerSmoothed(new Vector3(1.5f, 0f, 35f), 3f, 12f, 70f, 0f, 0f, 0f, 0.02f, out float rawD);
        float sTurnIn = PathFollower.SteerSmoothed(new Vector3(1.5f, 0f, 35f), 3f, 12f, 70f, 0f, 0.08f, 0f, 0.02f, out _);
        float sYawOver = PathFollower.SteerSmoothed(new Vector3(1.5f, 0f, 35f), 3f, 12f, 70f, 0f, 1.5f, 0f, 0.02f, out _);
        float sDriftOut = PathFollower.SteerSmoothed(new Vector3(0f, 0f, 35f), 3f, 12f, 70f, 3.0f, 0f, 0f, 0.02f, out _);
        float sMicroJitter = PathFollower.SteerSmoothed(new Vector3(0f, 0f, 45f), 3f, 12f, 85f, 0.15f, 0.02f, 0f, 0.02f, out _);
        Check(float.IsFinite(sBase) && rawD > 0f && sBase > 0f, "SteerSmoothed steers toward target with finite demand");
        Check(Mathf.Approximately(sTurnIn, sBase), $"SteerSmoothed does not overdrive steering while turning in (|yaw| < |desiredYaw|, {sTurnIn:F4} vs {sBase:F4})");
        Check(sYawOver < sBase, "SteerSmoothed excess yaw-rate phase-lead damping arrests overshoot");
        Check(sDriftOut < 0f, "SteerSmoothed lateral-velocity damping counters outward drift");
        Check(Mathf.Abs(sMicroJitter) < 0.002f, $"SteerSmoothed suppresses tiny high-speed straight jitter (got {sMicroJitter:F5})");
        float sSlew = PathFollower.SteerSmoothed(new Vector3(15f, 0f, 10f), 3f, 12f, 80f, 0f, 0f, 0f, 0.02f, out _);
        Check(sSlew > 0f && sSlew <= 0.20f, $"SteerSmoothed enforces high-speed slew cap per tick (got {sSlew:F3})");
        Check(PathFollower.SteerSmoothed(new Vector3(float.NaN, 0f, 10f), 3f, 12f, 50f, 0f, 0f, 0f, 0.02f, out float nanD) == 0f && nanD == 0f,
              "SteerSmoothed safely zeroes NaN target");

        // 3. PathFollower.SlewLateralOffset: smooth monotonic S-curve without overshoot + clamp velocity zeroing.
        float off = 0f, vel = 0f, prevOff = -1f;
        bool monotonic = true;
        for (int step = 0; step < 120; step++)
        {
            off = PathFollower.SlewLateralOffset(off, 3.5f, ref vel, 0.30f, 4.0f, 10f, 0.02f, -6f, 6f);
            monotonic &= off >= prevOff - 1e-4f && off <= 3.5f + 1e-3f;
            prevOff = off;
        }
        Check(monotonic && Mathf.Abs(off - 3.5f) < 0.05f, $"SlewLateralOffset converges smoothly without overshoot (end={off:F3})");
        float clampVel = 5f;
        float clamped = PathFollower.SlewLateralOffset(5.95f, 8.0f, ref clampVel, 0.25f, 4f, 12f, 0.05f, -6f, 6f);
        Check(Mathf.Approximately(clamped, 6f) && clampVel == 0f, "SlewLateralOffset clamps at boundary and zeroes velocity");

        // 4. PaceController 7-arg smooth coast-to-trail-brake, friction-circle trail-brake bleed & corner-exit throttle trim.
        PaceSettings pace = PaceProfileMapper.Map(0.8f, new OpponentIdentity("Pace", 0f, 0.5f, Color.white));
        PaceController.Command(50f, 50f, pace, 0f, 0f, out float t0, out float b0);
        PaceController.Command(50.5f, 50f, pace, 0f, 0f, out float tCoast, out float bCoast);
        PaceController.Command(51.0f, 50f, pace, 0f, 0f, out float tZero, out float bZero);
        PaceController.Command(52.0f, 50f, pace, 0f, 0f, out float tTrail, out float bTrail);
        PaceController.Command(52.0f, 50f, pace, 0.95f, 0f, out _, out float bTrailTurn);
        Check(t0 > tCoast && tCoast > tZero && Mathf.Abs(tZero) < 1e-4f && b0 == 0f && bCoast == 0f && bZero == 0f && tTrail == 0f && bTrail > 0f && bTrail < 0.6f,
              $"PaceController transitions continuously from cruise -> coast -> trail-brake (t={t0:F2}/{tCoast:F2}/{tZero:F2}, b={bZero:F2}/{bTrail:F2})");
        Check(bTrailTurn > 0f && bTrailTurn < bTrail, $"PaceController friction-circle bleeds moderate brake on hard turn-in ({bTrailTurn:F3} < {bTrail:F3})");
        PaceController.Command(40f, 60f, pace, 0f, 0f, out float tStraight, out _);
        PaceController.Command(40f, 60f, pace, 0.70f, 0f, out float tMidLock, out _);
        PaceController.Command(40f, 60f, pace, 0.95f, 0f, out float tLock, out _);
        PaceController.Command(40f, 60f, pace, 0f, 12f, out float tSlip, out _);
        Check(Mathf.Approximately(tMidLock, tStraight) && tLock < tStraight && tSlip < tStraight,
              "PaceController keeps full exit power up to 72% lock and progressively trims past peak lock/slip");

        // 4b. DrivingSafetyFilter smooth slipstream approach ease & urgency-scaled braking.
        var drsFull = new VehicleCommand { Throttle = 1f, Drs = true };
        // contactS = 0.55 * 60 / 20 = 1.65 s (in (1.50, 1.80] ease band) -> keeps DRS open while gently easing throttle.
        VehicleCommand slipEase = DrivingSafetyFilter.Apply(drsFull, 60f, 0.55f, 20f);
        Check(slipEase.Drs && slipEase.Throttle > 0.35f && slipEase.Throttle < 0.99f && slipEase.Brake == 0f,
              $"DrivingSafetyFilter eases throttle smoothly in (1.50, 1.80]s slipstream approach while keeping DRS (thr={slipEase.Throttle:F2}, drs={slipEase.Drs})");
        // Urgency-scaled braking below 0.75s: gentle at 0.66s (0.22 * 60 / 20), stronger at 0.30s (0.10 * 60 / 20, RacingHeadwayS).
        VehicleCommand brkMild = DrivingSafetyFilter.Apply(drsFull, 60f, 0.22f, 20f, DrivingSafetyFilter.RacingHeadwayS);
        VehicleCommand brkUrgent = DrivingSafetyFilter.Apply(drsFull, 60f, 0.10f, 20f, DrivingSafetyFilter.RacingHeadwayS);
        Check(brkMild.Brake > 0f && brkUrgent.Brake > brkMild.Brake + 0.1f,
              $"DrivingSafetyFilter urgency-scales braking cleanly ({brkMild.Brake:F2} < {brkUrgent.Brake:F2})");

        // 5. RacingLine.ShapeOffsets: distinct driver lines clamped strictly inside +-maxOffsetM, low straight curvature, corner bias fade.
        const int lineN = 120;
        var baseOff = new float[lineN];
        var baseK = new float[lineN];
        for (int i = 0; i < lineN; i++)
        {
            float theta = i * (2f * Mathf.PI / lineN);
            baseOff[i] = 4.5f * Mathf.Sin(theta);
            baseK[i] = (i >= 25 && i <= 45) ? 0.015f : 0f;
        }
        var aggDriver = new OpponentIdentity("Max Verstappen", 0.08f, 0.92f, Color.blue, 0.95f, 0.92f, 0.35f, "VER", 3, "Red Bull Racing");
        var smoothDriver = new OpponentIdentity("Valtteri Bottas", -0.01f, 0.44f, Color.black, 0.58f, 0.64f, 0.82f, "BOT", 77, "Cadillac");
        const float maxOff = 5.5f;
        float[] offAgg = RacingLine.ShapeOffsets(baseOff, baseK, lineN * 5f, aggDriver, maxOff);
        float[] offSmooth = RacingLine.ShapeOffsets(baseOff, baseK, lineN * 5f, smoothDriver, maxOff);
        float maxDiff = 0f, maxBound = 0f;
        for (int i = 0; i < lineN; i++)
        {
            maxDiff = Mathf.Max(maxDiff, Mathf.Abs(offAgg[i] - offSmooth[i]));
            maxBound = Mathf.Max(maxBound, Mathf.Max(Mathf.Abs(offAgg[i]), Mathf.Abs(offSmooth[i])));
        }
        Check(maxBound <= maxOff + 1e-4f, $"RacingLine.ShapeOffsets stays strictly inside +-{maxOff}m (got {maxBound:F3})");
        Check(maxDiff > 0.15f, $"RacingLine.ShapeOffsets gives drivers distinct realistic lines (maxDiff={maxDiff:F3}m)");
        // Straight-line hash bias must fade smoothly to 0 inside corners with low transition curvature (no lateral snap!).
        var flatOff = new float[lineN];
        var cloneA = new OpponentIdentity("DriverAlpha", 0f, 0.7f, Color.white, 0.75f, 0.7f, 0.5f, "ALP", 10, "TeamA");
        var cloneB = new OpponentIdentity("DriverOmega", 0f, 0.7f, Color.white, 0.75f, 0.7f, 0.5f, "OMG", 99, "TeamB");
        float[] offA = RacingLine.ShapeOffsets(flatOff, baseK, lineN * 5f, cloneA, maxOff);
        float[] offB = RacingLine.ShapeOffsets(flatOff, baseK, lineN * 5f, cloneB, maxOff);
        float maxStraightCurv = 0f;
        for (int i = 0; i < lineN; i++)
        {
            float d2 = Mathf.Abs(offA[(i + 1) % lineN] - 2f * offA[i] + offA[(i - 1 + lineN) % lineN]) / 25f;
            maxStraightCurv = Mathf.Max(maxStraightCurv, d2);
        }
        Check(Mathf.Abs(offA[35] - offB[35]) < 1e-4f && Mathf.Abs(offA[90] - offB[90]) > 0.05f && maxStraightCurv < 0.005f,
              $"RacingLine.ShapeOffsets fades straight bias smoothly into corners (apexDiff={Mathf.Abs(offA[35] - offB[35]):F5}, straightDiff={Mathf.Abs(offA[90] - offB[90]):F3}, maxCurv={maxStraightCurv:F5})");

        // 6. Upgraded ScriptedTacticalDriver (ScriptedTacticalContext): braking lock, closing-speed early overtake, 1-move defense, safe merge-back.
        var scripted = new ScriptedTacticalDriver();
        var baseCtx = new ScriptedTacticalContext
        {
            Now = 10f, SelfSpeedMs = 75f, CurrentSide = 0f, GapAheadM = 34f, AheadSpeedMs = 65f, AheadSide = 0f,
            PreferredSide = -1f, GapBehindM = 100f, BehindSpeedMs = 70f, CornerSide = 0f, BrakeInM = 300f,
            InBrakingZone = false, InSBend = false, LeftFree = true, RightFree = true, LeftClear = true, RightClear = true,
            LineMergeFree = true, DefensiveMovesOnStraight = 0, Aggression = 0.7f, Defending = 0.8f, Patience = 0.4f,
        };
        // Fast closing (10 m/s) at 34 m initiates overtake early, whereas non-closing at 34 m stays on line!
        var slowCloseCtx = baseCtx;
        slowCloseCtx.AheadSpeedMs = 76f;
        Check(new ScriptedTacticalDriver().Decide(in slowCloseCtx) == 0f, "ScriptedTacticalDriver: non-closing car 34m behind stays on line");
        Check(scripted.Decide(in baseCtx) == -1f && scripted.IsOvertaking, "ScriptedTacticalDriver: fast-closing car 34m behind pulls out early");

        // Braking-zone lane lock: does not move laterally while braking with a rival near.
        var brakeLockCtx = baseCtx;
        brakeLockCtx.GapAheadM = 12f;
        brakeLockCtx.InBrakingZone = true;
        brakeLockCtx.CurrentSide = 0f;
        Check(new ScriptedTacticalDriver().Decide(in brakeLockCtx) == 0f, "ScriptedTacticalDriver: locks lane in braking zone with rival near");

        // FIA 1-move defense before braking zone: defends when DefensiveMovesOnStraight == 0, holds when == 1.
        var defCtx = baseCtx;
        defCtx.GapAheadM = 200f;
        defCtx.GapBehindM = 12f;
        defCtx.BehindSpeedMs = 79f;
        defCtx.CornerSide = 1f;
        defCtx.BrakeInM = 110f;
        var defScripted = new ScriptedTacticalDriver();
        Check(defScripted.Decide(in defCtx) == 1f && defScripted.IsDefending, "ScriptedTacticalDriver: covers inside before corner when threatened");
        defCtx.DefensiveMovesOnStraight = 1;
        Check(new ScriptedTacticalDriver().Decide(in defCtx) == 0f, "ScriptedTacticalDriver: respects FIA 1-move defensive cap");

        // Safe merge-back: holds current off-line lane while LineMergeFree == false, merges when true.
        var mergeCtx = baseCtx;
        mergeCtx.GapAheadM = 200f;
        mergeCtx.CurrentSide = 1f;
        mergeCtx.LineMergeFree = false;
        Check(new ScriptedTacticalDriver().Decide(in mergeCtx) == 1f, "ScriptedTacticalDriver: holds off-line lane when merge-back is blocked");
        mergeCtx.LineMergeFree = true;
        Check(new ScriptedTacticalDriver().Decide(in mergeCtx) == 0f, "ScriptedTacticalDriver: merges back to line cleanly once clear");
    }

    /// <summary>A steering-lock speed cap lowers that point of the AI's own speed profile, and the braking pass reaches it.</summary>
    /// <summary>v1.2 D04 lookahead duel cases. Pure: the forecasts are fixed numbers, no scene.</summary>
    private static void CheckTactics()
    {
        // v1.2 D04 lattice duel cases (Editor/LatticeCases.cs). Pure, no scene.
        LatticeCases.Run(Check);
        // Path conflict (lattice races 1-3, first chicane): a car 5 m right of the line, the line sweeping right toward the edge.
        System.Func<float, float> sweep = s => Mathf.Lerp(2f, 4.4f, Mathf.InverseLerp(300f, 340f, s));
        Check(AIDriver.PathsMeet(sweep, 300f, 40f, 5f, 0f, 65f, 7f), "path conflict: lanes that converge at the track edge meet");
        Check(!AIDriver.PathsMeet(s => 0f, 300f, 40f, 4f, 0f, 65f, 7f), "path conflict: parallel lanes 4 m apart on a straight do not");

        float t = TacticalWorldModel.TimeTo(d => 50f, v => 0f, d => 1f, 0f, 50f, 100f, 1000f);
        Check(Mathf.Abs(t - 2f) < 0.06f, "world model: 100 m at a steady 50 m/s takes 2 s");
        Check(Mathf.Abs(TacticalWorldModel.TimeTo(d => 50f, v => 0f, d => 1f, 990f, 50f, 40f, 1000f) - 1f) < 0.06f, "world model wraps the start line");
        Check(TacticalWorldModel.TimeTo(d => 50f, v => 0f, d => 0.5f, 0f, 50f, 100f, 1000f) < t - 0.5f, "a shorter lane (stretch < 1) is quicker");

        var id = new OpponentIdentity("duel", 0f, 0.5f, Color.white, 0.5f, 1f, 0f); // patience 0: attacks on any predicted gain
        TacticalContext Duel() => new TacticalContext
        {
            Now = 10f, SpeedMs = 60f, SplineM = 100f, LoopM = 2000f, CurrentSide = 0f, BrakeDecelMs2 = 28f, Lap = 1,
            LeftFree = true, LineFree = false, RightFree = true, LeftClear = true, LineClear = false, RightClear = true,
            HasAhead = true, GapAheadM = 8f, AheadSpeedMs = 55f, AheadSide = 0f, CornerSide = 1f, BrakeInM = 80f, CornerExitM = 300f,
            SelfTime = (side, late, to) => side > 0f && late ? 3.0f : 3.5f, // down the inside, braking later, it gets to the exit first
            AheadTime = to => 3.3f,
            BehindTime = (side, late, to) => 9f,
        };
        var attacker = new LookaheadTacticalDriver(id);
        TacticalDecision d1 = attacker.Decide(Duel());
        Check(d1.Started && d1.Maneuver == Maneuver.AttackInside && d1.Side == 1f && d1.Late, $"faster into the corner with the inside free: attack the inside ({d1.Reason})");
        TacticalContext held = Duel();
        held.Now = 10.1f;
        Check(attacker.Decide(held).Maneuver == Maneuver.AttackInside, "a committed attack is held");
        held.RightClear = false;
        Check(attacker.Decide(held).Maneuver == Maneuver.BackOut, "a committed attack backs out when the inside closes");

        TacticalContext noRoom = Duel();
        noRoom.RightFree = false;
        Check(new LookaheadTacticalDriver(id).Decide(noRoom).Maneuver != Maneuver.AttackInside, "no room on the inside: no inside attack");
        TacticalContext apex = Duel(); // race 30: at the apex no braking zone is ahead; it read as a straight
        apex.CornerSide = 0f;
        apex.InCorner = true;
        Check(!new LookaheadTacticalDriver(id).Decide(apex).Started, "in a corner past its braking zone: no new maneuver");
        TacticalContext lapOne = Duel(); // races 31-34: lap-1 pile-ups after the first chicane
        lapOne.Calm = true;
        Check(!new LookaheadTacticalDriver(id).Decide(lapOne).Started, "opening-lap calm zone: no new maneuver");
        TacticalContext noAbort = Duel(); // closing 40 m/s needs 1600 / (2 * 0.8 * 28) = 36 m of the 25 m there is
        noAbort.SpeedMs = 80f;
        noAbort.AheadSpeedMs = 40f;
        noAbort.GapAheadM = 30f;
        Check(new LookaheadTacticalDriver(id).Decide(noAbort).Maneuver != Maneuver.AttackInside, "a late inside attack with no way to back out is rejected");
        TacticalContext small = Duel();
        small.AheadTime = to => 3.1f; // 0.1 s predicted gain
        var patient = new LookaheadTacticalDriver(new OpponentIdentity("calm", 0f, 0.5f, Color.white, 0.5f, 0.5f, 1f));
        Check(patient.Decide(small).Maneuver != Maneuver.AttackInside, "a patient driver needs a bigger predicted gain");

        // Defence: the car 10 m behind would reach the exit first down the inside; covering it leaves it no better way.
        TacticalContext Chased() => new TacticalContext
        {
            Now = 20f, SpeedMs = 60f, SplineM = 100f, LoopM = 2000f, CurrentSide = 0f, BrakeDecelMs2 = 28f, Lap = 1,
            LeftFree = true, LineFree = true, RightFree = true, LeftClear = true, LineClear = true, RightClear = true, LineMergeFree = true,
            HasBehind = true, GapBehindM = 10f, BehindSpeedMs = 62f, CornerSide = 1f, BrakeInM = 100f, CornerExitM = 300f,
            SelfTime = (side, late, to) => side > 0f ? 3.1f : 3.0f,
            AheadTime = to => 9f,
            BehindTime = (side, late, to) => side > 0f && late ? 2.9f : 3.4f,
        };
        var defender = new LookaheadTacticalDriver(id);
        TacticalDecision dd = defender.Decide(Chased());
        Check(dd.Started && dd.Maneuver == Maneuver.DefendInside && dd.Side == 1f, $"a threatened car covers the inside ({dd.Reason})");
        TacticalContext exit = Chased();
        exit.Now = 22f;
        exit.SplineM = 320f;
        exit.CurrentSide = 1f;
        Check(defender.Decide(exit).Ended, "the defence ends at the corner exit");
        TacticalContext again = Chased();
        again.Now = 23f;
        again.SplineM = 120f;
        Check(defender.Decide(again).Maneuver == Maneuver.HoldLine, "one defensive move per corner");
        TacticalContext calm = Chased();
        calm.BehindTime = (side, late, to) => 3.5f; // no threat
        Check(new LookaheadTacticalDriver(id).Decide(calm).Maneuver == Maneuver.HoldLine, "no threat behind: no defence");
    }

    /// <summary>Phase 2-3 checks: multi-branch action-conditioned world model, constraints, fallback, and style-driven hairpin duel flip.</summary>
    private static void CheckActionConditionedTacticsAndStyle()
    {
        // Hairpin corner dynamics: apex around splineM = 200m (slow ~22 m/s), straight entry 62 m/s, exit 260m.
        // Inside lane (+1 right) has tighter radius (slightly slower apex/exit) but shorter arc (stretch 0.90).
        // Racing line (0) has higher apex/exit speed (stretch 1.00).
        ActionConditionedWorldModel.RolloutDynamics HairpinDyn() => new ActionConditionedWorldModel.RolloutDynamics
        {
            SelfPlanSpeed = (side, late, d) =>
            {
                float distToApex = Mathf.Abs(d - 200f);
                float baseApex = side > 0f ? 23.0f : side < 0f ? 23.8f : 25.5f;
                float cornerV = distToApex < 45f ? baseApex + (distToApex / 45f) * 20f : 64f;
                return late && d < 205f ? cornerV * 1.13f : cornerV;
            },
            OpponentPlanSpeed = (side, late, d) =>
            {
                float distToApex = Mathf.Abs(d - 200f);
                float baseApex = side > 0f ? 23.2f : side < 0f ? 24.0f : 25.6f;
                float cornerV = distToApex < 45f ? baseApex + (distToApex / 45f) * 20f : 65f;
                return late && d < 205f ? cornerV * 1.13f : cornerV;
            },
            AccelAt = (v, drag) => Mathf.Max(2f, 11f - 0.08f * v),
            LaneStretch = (side, d) => (d >= 180f && d <= 220f) ? (side > 0f ? 0.93f : side < 0f ? 1.07f : 1.00f) : 1.00f,
            RacingLineOffset = d => 0f,
        };

        DuelSnapshot HairpinDefendSnap(string oppId) => new DuelSnapshot
        {
            TimestampS = 30f, SelfId = "AI_Lead", OpponentId = oppId, OpponentIsAhead = false,
            Lap = 2, SplineM = 115f, LoopM = 2500f, TrackHalfWidthM = 9f, Curvature = 0.015f,
            SelfSpeedMs = 60f, SelfLateralM = 0f, SelfSide = 0f, SelfBrakeDecelMs2 = 26f, SelfDragScale = 1f,
            HasOpponent = true, GapM = -9f, OpponentSpeedMs = 63f, OpponentLateralM = 0f, OpponentSide = 0f,
            ClosingSpeedMs = 3f, HasOverlap = false,
            LeftFree = true, LineFree = true, RightFree = true, LeftClear = true, LineClear = true, RightClear = true,
            LineMergeFree = true, CornerSide = 1f, BrakeInM = 50f, CornerExitM = 275f,
        };

        var dyn = HairpinDyn();
        var templateModel = new TemplateTacticalResponseModel();

        // Phase 2: HoldLine vs DefendInside rollouts must produce meaningfully different branch forecasts.
        var holdCand = new ManeuverCandidate { Maneuver = Maneuver.HoldLine, TargetSide = 0f, PaceScale = 1f, HorizonM = 275f };
        var defCand = new ManeuverCandidate { Maneuver = Maneuver.DefendInside, TargetSide = 1f, PaceScale = 1f, HorizonM = 275f };
        var neutral = OpponentStyleEstimate.Neutral("rival");
        CandidateForecast fHold = ActionConditionedWorldModel.Predict(HairpinDefendSnap("rival"), neutral, holdCand, dyn, templateModel);
        CandidateForecast fDef = ActionConditionedWorldModel.Predict(HairpinDefendSnap("rival"), neutral, defCand, dyn, templateModel);
        Check(fHold.Feasible && fDef.Feasible && fHold.Branches.Count >= 3 && fDef.Branches.Count >= 3,
              "Phase 2: action-conditioned world model rolls out multiple weighted opponent-response branches");
        Check(Mathf.Abs(fHold.ExpectedMarginS - fDef.ExpectedMarginS) > 0.01f,
              $"Phase 2: HoldLine ({fHold.ExpectedMarginS:+0.00}s) and DefendInside ({fDef.ExpectedMarginS:+0.00}s) forecasts differ meaningfully");

        // Phase 2: Invalid moves rejected (no abort path for late inside lunge, track crossing, missing dynamics fallback).
        DuelSnapshot attackSnap = HairpinDefendSnap("target");
        attackSnap.OpponentIsAhead = true;
        attackSnap.GapM = 22f;
        attackSnap.SelfSpeedMs = 82f;
        attackSnap.OpponentSpeedMs = 42f; // closing 40 m/s -> stop dist ~38m > 17m -> no abort path!
        attackSnap.ClosingSpeedMs = 40f;
        var lateInside = new ManeuverCandidate { Maneuver = Maneuver.AttackInside, TargetSide = 1f, LateBraking = true, PaceScale = 1f, HorizonM = 275f };
        CandidateForecast fUnsafe = ActionConditionedWorldModel.Predict(attackSnap, neutral, lateInside, dyn, templateModel);
        Check(!fUnsafe.Feasible && fUnsafe.RejectReason == "no feasible abort path",
              $"Phase 2: late inside attack without feasible abort path is rejected (got {fUnsafe.RejectReason})");

        // Missing dynamics -> safe fallback (never crashes or blocks safe driving).
        var driver = new ActionConditionedTacticalDriver(new OpponentIdentity("fb", 0f, 0.5f, Color.white, 0.5f, 0.5f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel);
        ManeuverPlan fbPlan = driver.Decide(HairpinDefendSnap("rival"), neutral, default);
        Check(fbPlan != null && fbPlan.UsedFallback, "Phase 2: missing forecast dynamics gracefully activates safe fallback");

        // Multi-car traffic -> conservative fallback (does not pretend duel model covers whole field).
        DuelSnapshot trafficSnap = HairpinDefendSnap("rival");
        trafficSnap.NearbyTrafficCount = 3;
        ManeuverPlan trafficPlan = driver.Decide(trafficSnap, neutral, dyn);
        Check(trafficPlan.UsedFallback && trafficPlan.Maneuver == Maneuver.HoldLine, "Phase 2: multi-car traffic triggers conservative policy");

        // Straight-line DRS/slipstream overtaking check: car closing with DRS on a straight (even with T1 180 m ahead) must choose PassStraight over HoldLine!
        var straightSnap = new DuelSnapshot
        {
            TimestampS = 40f, SelfId = "Max Verstappen", OpponentId = "Lando Norris", OpponentIsAhead = true,
            Lap = 2, SplineM = 200f, LoopM = 2500f, TrackHalfWidthM = 9f, Curvature = 0f,
            SelfSpeedMs = 80f, SelfLateralM = 0f, SelfSide = 0f, SelfBrakeDecelMs2 = 27f, SelfDragScale = 0.62f, // DRS open!
            HasOpponent = true, GapM = 18f, OpponentSpeedMs = 78f, OpponentLateralM = 0f, OpponentSide = 0f,
            ClosingSpeedMs = 2f, HasOverlap = false,
            LeftFree = true, LineFree = false, RightFree = true, LeftClear = true, LineClear = false, RightClear = true,
            LineMergeFree = false, CornerSide = 1f, BrakeInM = 180f, CornerExitM = 580f,
        };
        var straightDyn = new ActionConditionedWorldModel.RolloutDynamics
        {
            SelfPlanSpeed = (side, late, d) => 110f,
            OpponentPlanSpeed = (side, late, d) => 110f,
            AccelAt = (v, drag) => Mathf.Max(0.5f, (750000f / Mathf.Max(10f, v) - 0.5f * 1.225f * 1.4f * drag * v * v) / 800f),
            OpponentDragScale = 1f,
            LaneStretch = (side, d) => 1f,
            RacingLineOffset = d => 0f,
        };
        var straightDriver = new ActionConditionedTacticalDriver(new OpponentIdentity("Max", 0.08f, 0.9f, Color.blue, 0.95f, 0.9f, 0.35f), TacticalVariant.ActionConditionedTemplate, templateModel);
        ManeuverPlan straightPlan = straightDriver.Decide(straightSnap, neutral, straightDyn);
        Check(straightPlan.Started && straightPlan.Maneuver == Maneuver.PassStraight && straightPlan.TargetSide != 0f,
              $"DRS straight-line check: car with DRS behind slower rival must pull out for PassStraight (got {straightPlan.Maneuver}, side={straightPlan.TargetSide}, reason={straightPlan.Reason})");

        // FIA F1 Rule checks: ISC Appendix L Ch. IV §2(b) Defending & Weaving on a Straight + Moving Under Braking.
        var weaveMon = new StraightWeavingMonitor();
        Check(!weaveMon.Step(0f, 0f, 75f, true), "FIA weaving: baseline on straight is legal");
        Check(!weaveMon.Step(2.5f, 0f, 75f, true) && weaveMon.MovesOnCurrentStraight == 1, "FIA weaving: 1st defensive move off line is legal");
        Check(!weaveMon.Step(0f, 0f, 75f, true), "FIA §2(b) weaving: 1 defensive move + legal return to racing line is legal");
        Check(weaveMon.Step(2.5f, 0f, 75f, true), "FIA §2(b) weaving: 3rd direction swing on same straight triggers infringement");
        Check(!weaveMon.Step(0f, 0f, 75f, true), "FIA weaving: flagged at most once per straight");
        Check(!weaveMon.Step(0f, 0.02f, 45f, true) && weaveMon.MovesOnCurrentStraight == 0, "FIA weaving: resets cleanly in corner");

        // Opposite-side defensive crossing on a straight is illegal (0 -> +2.5 -> -2.0 and +2.5 -> -2.0).
        var crossMon = new StraightWeavingMonitor();
        Check(!crossMon.Step(0f, 0f, 80f, true) && !crossMon.Step(2.5f, 0f, 80f, true), "FIA crossing: initial move to one side is legal");
        Check(crossMon.Step(-2.0f, 0f, 80f, true), "FIA §2(b) crossing: crossing from +side to -side defensively triggers infringement");
        var directCrossMon = new StraightWeavingMonitor();
        Check(!directCrossMon.Step(2.5f, 0f, 80f, true) && directCrossMon.Step(-2.0f, 0f, 80f, true), "FIA §2(b) crossing: direct track-crossing from +2.5 to -2.0 triggers infringement");

        // Smooth gradual 1 defensive move + return to racing line (peak tracking) stays legal.
        var smoothWeaveMon = new StraightWeavingMonitor();
        bool smoothFlagged = false;
        foreach (float lat in new[] { 0f, 0.8f, 1.6f, 2.4f, 3.0f, 2.2f, 1.4f, 0.6f, 0f })
            smoothFlagged |= smoothWeaveMon.Step(lat, 0f, 80f, true);
        Check(!smoothFlagged, "FIA §2(b) weaving: smooth gradual 1 defensive move + return to line is legal");

        // Attacking car pulling out/merging back around a close car ahead is NEVER flagged for defensive weaving.
        var atkWeaveMon = new StraightWeavingMonitor();
        bool atkFlagged = false;
        foreach (float lat in new[] { 0f, 2.5f, 0f, 2.5f, -2.5f, 0f })
            atkFlagged |= atkWeaveMon.Step(lat, 0f, 82f, true, isAttackingAhead: true);
        Check(!atkFlagged, "FIA §2(b) weaving: attacking car pulling out/returning is NEVER flagged");

        var brakeMon = new MovingUnderBrakingMonitor();
        Check(!brakeMon.Step(0f, 0.7f, 65f, true), "FIA braking move: starting braking on line is legal");
        Check(!brakeMon.Step(0.6f, 0.7f, 55f, true), "FIA braking move: minor drift (< 1.6 m) is legal");
        Check(brakeMon.Step(2.0f, 0.7f, 45f, true), "FIA braking move: >= 1.6 m lateral shift under braking with rival close triggers infringement");

        DuelSnapshot brakingSnap = HairpinDefendSnap("rival");
        brakingSnap.InBrakingZone = true;
        var brakeDriver = new ActionConditionedTacticalDriver(new OpponentIdentity("Def", 0f, 0.8f, Color.white, 0.8f, 0.95f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel);
        ManeuverPlan brakePlan = brakeDriver.Decide(brakingSnap, neutral, dyn);
        Check(brakePlan.Maneuver == Maneuver.HoldLine && Mathf.Approximately(brakePlan.TargetSide, brakingSnap.SelfSide),
              $"FIA moving under braking: AI must hold line in braking zone (got {brakePlan.Maneuver}, side={brakePlan.TargetSide})");

        DuelSnapshot secondMoveSnap = HairpinDefendSnap("rival");
        secondMoveSnap.DefensiveMovesOnStraight = 1;
        CandidateForecast secondMoveFc = ActionConditionedWorldModel.Predict(secondMoveSnap, neutral, new ManeuverCandidate
        {
            Maneuver = Maneuver.DefendInside, TargetSide = 1f, PaceScale = 1f, HorizonM = secondMoveSnap.CornerExitM
        }, dyn, templateModel);
        Check(!secondMoveFc.Feasible && secondMoveFc.RejectReason.Contains("one defensive move"),
              $"FIA one-move rule: 2nd defensive move on same straight must be rejected (got feasible={secondMoveFc.Feasible}, reason={secondMoveFc.RejectReason})");

        // Widened DefendInside window: fast car approaching a corner at BrakeInM = 140 m (v = 85 m/s, well before braking zone)
        // must evaluate and commit DefendInside against a closing LateBraker!
        var earlyStyleEst = new PlayerStyleEstimator();
        earlyStyleEst.SeedHistory("EarlyLateBraker", false, new[]
        {
            OpponentResponse.LateBrake, OpponentResponse.LateBrake, OpponentResponse.LateBrake,
            OpponentResponse.LateBrake, OpponentResponse.LateBrake, OpponentResponse.LateBrake,
        });
        DuelSnapshot earlyDefSnap = new DuelSnapshot
        {
            TimestampS = 50f, SelfId = "AI_Lead", OpponentId = "EarlyLateBraker", OpponentIsAhead = false,
            Lap = 2, SplineM = 100f, LoopM = 2500f, TrackHalfWidthM = 9f, Curvature = 0.001f,
            SelfSpeedMs = 85f, SelfLateralM = 0f, SelfSide = 0f, SelfBrakeDecelMs2 = 28f, SelfDragScale = 1f,
            HasOpponent = true, GapM = -10f, OpponentSpeedMs = 88f, OpponentLateralM = 0f, OpponentSide = 0f,
            ClosingSpeedMs = 3f, HasOverlap = false,
            LeftFree = true, LineFree = true, RightFree = true, LeftClear = true, LineClear = true, RightClear = true,
            LineMergeFree = true, CornerSide = 1f, BrakeInM = 140f, CornerExitM = 365f,
        };
        var earlyDefDyn = new ActionConditionedWorldModel.RolloutDynamics
        {
            SelfPlanSpeed = (side, late, d) =>
            {
                float distToApex = Mathf.Abs(d - 290f);
                float baseApex = side > 0f ? 23.0f : side < 0f ? 23.8f : 25.5f;
                float cornerV = distToApex < 50f ? baseApex + (distToApex / 50f) * 30f : 86f;
                return late && d < 295f ? cornerV * 1.13f : cornerV;
            },
            OpponentPlanSpeed = (side, late, d) =>
            {
                float distToApex = Mathf.Abs(d - 290f);
                float baseApex = side > 0f ? 23.2f : side < 0f ? 24.0f : 25.6f;
                float cornerV = distToApex < 50f ? baseApex + (distToApex / 50f) * 30f : 88f;
                return late && d < 295f ? cornerV * 1.13f : cornerV;
            },
            AccelAt = (v, drag) => Mathf.Max(2f, 11f - 0.08f * v),
            LaneStretch = (side, d) => (d >= 270f && d <= 310f) ? (side > 0f ? 0.93f : side < 0f ? 1.07f : 1.00f) : 1.00f,
            RacingLineOffset = d => 0f,
        };
        var earlyDefDriver = new ActionConditionedTacticalDriver(new OpponentIdentity("EarlyDef", 0f, 0.7f, Color.white, 0.7f, 0.85f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel);
        ManeuverPlan earlyDefPlan = earlyDefDriver.Decide(earlyDefSnap, earlyStyleEst.Estimate("EarlyLateBraker", false), earlyDefDyn);
        Check(earlyDefPlan.Started && earlyDefPlan.Maneuver == Maneuver.DefendInside && earlyDefPlan.TargetSide == 1f,
              $"Widened DefendInside window: chaser at BrakeInM=140m (85m/s) must trigger DefendInside (got {earlyDefPlan.Maneuver}, reason={earlyDefPlan.Reason})");

        // Pass completion & alongside horizon extension on PassStraight:
        // Do NOT end early at _committedHorizonM while overlapped or closing within 10 m; complete cleanly only once clearly ahead!
        var passDriver = new ActionConditionedTacticalDriver(new OpponentIdentity("Max", 0.08f, 0.9f, Color.blue, 0.95f, 0.9f, 0.35f), TacticalVariant.ActionConditionedTemplate, templateModel);
        ManeuverPlan pStart = passDriver.Decide(straightSnap, neutral, straightDyn);
        Check(pStart.Started && pStart.Maneuver == Maneuver.PassStraight, "Pass completion check: PassStraight commits cleanly");
        float commitSide = pStart.TargetSide;
        float commitHorizon = pStart.HorizonM;

        // Past horizon while still closing within 10 m -> MUST extend commitment!
        DuelSnapshot closingPastH = straightSnap;
        closingPastH.TimestampS = 41.5f;
        closingPastH.SplineM = commitHorizon + 12f;
        closingPastH.SelfSide = commitSide;
        closingPastH.GapM = 6f;
        closingPastH.ClosingSpeedMs = 3f;
        closingPastH.HasOverlap = false;
        closingPastH.BrakeInM = 80f;
        closingPastH.CornerExitM = commitHorizon + 120f;
        ManeuverPlan pClosing = passDriver.Decide(closingPastH, neutral, straightDyn);
        Check(!pClosing.Ended && pClosing.Maneuver == Maneuver.PassStraight,
              $"Pass completion: active PassStraight closing within 10m past horizon must extend (got {pClosing.Maneuver}, ended={pClosing.Ended}, reason={pClosing.Reason})");

        // Past horizon while actively alongside (HasOverlap = true, even with nose slightly ahead) -> hold parallel lane!
        DuelSnapshot overlapPastH = closingPastH;
        overlapPastH.TimestampS = 42.5f;
        overlapPastH.SplineM = commitHorizon + 140f;
        overlapPastH.OpponentIsAhead = false;
        overlapPastH.GapM = -2f;
        overlapPastH.HasOverlap = true;
        ManeuverPlan pOverlap = passDriver.Decide(overlapPastH, neutral, straightDyn);
        Check(!pOverlap.Ended && pOverlap.Maneuver == Maneuver.PassStraight && Mathf.Approximately(pOverlap.TargetSide, commitSide),
              $"Pass completion: nose-ahead while overlapped must hold parallel lane without chopping (got {pOverlap.Maneuver}, ended={pOverlap.Ended}, side={pOverlap.TargetSide})");

        // Cleanly clear ahead (!OpponentIsAhead && !HasOverlap) -> completes as "pass completed"!
        DuelSnapshot clearAhead = overlapPastH;
        clearAhead.TimestampS = 43.2f;
        clearAhead.SplineM = commitHorizon + 180f;
        clearAhead.GapM = -7f;
        clearAhead.HasOverlap = false;
        clearAhead.LineMergeFree = true;
        ManeuverPlan pDone = passDriver.Decide(clearAhead, neutral, straightDyn);
        Check(pDone.Ended && pDone.Reason == "pass completed" && pDone.TargetSide == 0f,
              $"Pass completion: clear ahead without overlap completes cleanly (ended={pDone.Ended}, reason={pDone.Reason}, side={pDone.TargetSide})");

        // Zero-GC pooled PredictInto matches Predict identically.
        var dstForecast = new CandidateForecast();
        var branchPool = new ResponseBranchForecast[OpponentStyleEstimate.ResponseCount];
        for (int b = 0; b < branchPool.Length; b++) branchPool[b] = new ResponseBranchForecast();
        CandidateForecast fDefPooled = ActionConditionedWorldModel.PredictInto(HairpinDefendSnap("rival"), neutral, defCand, dyn, templateModel, dstForecast, branchPool);
        Check(ReferenceEquals(fDefPooled, dstForecast) && Mathf.Abs(fDefPooled.ExpectedMarginS - fDef.ExpectedMarginS) < 1e-5f
              && Mathf.Abs(fDefPooled.ExpectedRisk - fDef.ExpectedRisk) < 1e-5f && fDefPooled.Branches.Count == fDef.Branches.Count,
              "ActionConditionedWorldModel.PredictInto matches Predict using pooled buffers");

        // Slingshot tow discipline, corner-inside PassStraight setup, defense threat gating, futile AttackOutside suppression & abort cooldown.
        var towDriver = new ActionConditionedTacticalDriver(new OpponentIdentity("Max", 0.08f, 0.9f, Color.blue, 0.95f, 0.9f, 0.35f), TacticalVariant.ActionConditionedTemplate, templateModel);
        DuelSnapshot farTowSnap = straightSnap;
        farTowSnap.SelfSpeedMs = 85f;
        farTowSnap.OpponentSpeedMs = 82f;
        farTowSnap.ClosingSpeedMs = 3f;
        farTowSnap.GapM = 34f;
        farTowSnap.BrakeInM = 280f;
        farTowSnap.LineClear = true;
        ManeuverPlan farTowPlan = towDriver.Decide(farTowSnap, neutral, straightDyn);
        Check(!farTowPlan.Started && farTowPlan.Maneuver == Maneuver.FollowTow && farTowPlan.TargetSide == 0f,
              $"Slingshot tow discipline: far back on straight (34m, +3m/s) stays in FollowTow (got {farTowPlan.Maneuver}, started={farTowPlan.Started})");

        DuelSnapshot closePullOutSnap = farTowSnap;
        closePullOutSnap.GapM = 20f;
        closePullOutSnap.BrakeInM = 220f;
        closePullOutSnap.CornerSide = 1f;
        ManeuverPlan closePullPlan = towDriver.Decide(closePullOutSnap, neutral, straightDyn);
        Check(closePullPlan.Started && closePullPlan.Maneuver == Maneuver.PassStraight && closePullPlan.TargetSide == 1f,
              $"Slingshot pull-out: inside trigger range (20m) commits PassStraight preferring CornerSide +1 (got {closePullPlan.Maneuver}, side={closePullPlan.TargetSide})");

        // Post-abort cooldown: if PassStraight aborts (lane closed), immediate next 0.1s tick suppresses re-attack oscillation.
        DuelSnapshot closedSnap = closePullOutSnap;
        closedSnap.TimestampS = closePullOutSnap.TimestampS + 0.2f;
        closedSnap.RightClear = false;
        ManeuverPlan backOutPlan = towDriver.Decide(closedSnap, neutral, straightDyn);
        Check(backOutPlan.Maneuver == Maneuver.BackOut, "PassStraight aborts cleanly when lane closes");
        DuelSnapshot nextTickSnap = closePullOutSnap;
        nextTickSnap.TimestampS = closedSnap.TimestampS + 0.1f;
        ManeuverPlan cooldownPlan = towDriver.Decide(nextTickSnap, neutral, straightDyn);
        Check(!cooldownPlan.Started, $"Post-abort cooldown suppresses immediate re-attack oscillation (got {cooldownPlan.Maneuver}, started={cooldownPlan.Started})");

        // Defense threat gating: distant slow chaser -> HoldLine; fast DRS chaser -> DefendInside.
        DuelSnapshot distantSlowChaser = earlyDefSnap;
        distantSlowChaser.GapM = -22f;
        distantSlowChaser.OpponentSpeedMs = 83.5f;
        distantSlowChaser.ClosingSpeedMs = -1.5f;
        var calmDefDyn = earlyDefDyn;
        calmDefDyn.OpponentDragScale = 1f;
        ManeuverPlan noOverDefPlan = new ActionConditionedTacticalDriver(new OpponentIdentity("DefCalm", 0f, 0.7f, Color.white, 0.7f, 0.85f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel)
            .Decide(distantSlowChaser, earlyStyleEst.Estimate("EarlyLateBraker", false), calmDefDyn);
        Check(!noOverDefPlan.Started && noOverDefPlan.Maneuver == Maneuver.HoldLine,
              $"Defense threat gating: distant slow chaser (-22m, -1.5m/s) does NOT trigger DefendInside (got {noOverDefPlan.Maneuver})");

        DuelSnapshot drsChaser = earlyDefSnap;
        drsChaser.GapM = -20f;
        drsChaser.OpponentSpeedMs = 88.5f;
        drsChaser.ClosingSpeedMs = 3.5f;
        drsChaser.BrakeInM = 150f;
        var drsDefDyn = earlyDefDyn;
        drsDefDyn.OpponentDragScale = 0.50f;
        ManeuverPlan drsDefPlan = new ActionConditionedTacticalDriver(new OpponentIdentity("DefDrs", 0f, 0.7f, Color.white, 0.7f, 0.85f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel)
            .Decide(drsChaser, earlyStyleEst.Estimate("EarlyLateBraker", false), drsDefDyn);
        Check(drsDefPlan.Started && drsDefPlan.Maneuver == Maneuver.DefendInside,
              $"Defense threat gating: fast-closing DRS chaser (-20m, +3.5m/s, drag=0.50) triggers DefendInside (got {drsDefPlan.Maneuver})");

        // Distant non-closing car approaching corner must NOT launch a futile AttackOutside.
        DuelSnapshot futileOutSnap = HairpinDefendSnap("target");
        futileOutSnap.OpponentIsAhead = true;
        futileOutSnap.GapM = 24f;
        futileOutSnap.SelfSpeedMs = 60f;
        futileOutSnap.OpponentSpeedMs = 60f;
        futileOutSnap.ClosingSpeedMs = 0f;
        futileOutSnap.BrakeInM = 75f;
        futileOutSnap.RightFree = false; // inside blocked, only outside (-1) free
        futileOutSnap.RightClear = false;
        ManeuverPlan futileOutPlan = new ActionConditionedTacticalDriver(new OpponentIdentity("Atk", 0f, 0.8f, Color.white, 0.8f, 0.7f, 0.2f), TacticalVariant.ActionConditionedTemplate, templateModel)
            .Decide(futileOutSnap, neutral, dyn);
        Check(futileOutPlan.Maneuver != Maneuver.AttackOutside,
              $"Corner attack gating: distant non-closing car (24m, 0m/s) does NOT launch futile AttackOutside (got {futileOutPlan.Maneuver})");

        // Phase 3 / First Demo Acceptance Check:
        // IDENTICAL hairpin starting gap, difficulty, and geometry produce DIFFERENT defensible decisions
        // against a LateBraker observed history vs a SwitchbackProne observed history — driven by forecasted outcomes!
        var styleEst = new PlayerStyleEstimator();
        styleEst.SeedHistory("LateBrakerBot", false, new[]
        {
            OpponentResponse.LateBrake, OpponentResponse.LateBrake, OpponentResponse.LateBrake,
            OpponentResponse.LateBrake, OpponentResponse.LateBrake, OpponentResponse.LateBrake
        });
        styleEst.SeedHistory("SwitchbackBot", false, new[]
        {
            OpponentResponse.Switchback, OpponentResponse.Switchback, OpponentResponse.Switchback,
            OpponentResponse.Switchback, OpponentResponse.Switchback, OpponentResponse.Switchback
        });
        OpponentStyleEstimate lateStyle = styleEst.Estimate("LateBrakerBot", false);
        OpponentStyleEstimate switchStyle = styleEst.Estimate("SwitchbackBot", false);
        Check(!lateStyle.IsNeutralPrior && lateStyle.PLateBrake > 0.5f && switchStyle.PSwitchback > 0.5f,
              "Phase 3: PlayerStyleEstimator updates posterior from completed observed encounters");

        var defenderId = new OpponentIdentity("Defender", 0f, 0.5f, Color.white, 0.5f, 0.7f, 0.1f);
        var vsLate = new ActionConditionedTacticalDriver(defenderId, TacticalVariant.ActionConditionedTemplate, templateModel)
            .Decide(HairpinDefendSnap("LateBrakerBot"), lateStyle, dyn);
        var vsSwitch = new ActionConditionedTacticalDriver(defenderId, TacticalVariant.ActionConditionedTemplate, templateModel)
            .Decide(HairpinDefendSnap("SwitchbackBot"), switchStyle, dyn);
        Check(vsLate.Maneuver == Maneuver.DefendInside && vsSwitch.Maneuver == Maneuver.HoldLine,
              $"Phase 3 demo check (template): identical hairpin defends against LateBraker ({vsLate.Maneuver}: {vsLate.Reason}) and holds line against SwitchbackProne ({vsSwitch.Maneuver}: {vsSwitch.Reason})");

        ModelRegistry.Reload();
        if (ModelRegistry.TacticalResponseEnsemble != null)
        {
            var neuralModel = new NeuralTacticalResponseModel(ModelRegistry.TacticalResponseEnsemble);
            var nLate = new ActionConditionedTacticalDriver(defenderId, TacticalVariant.ActionConditionedNeural, neuralModel)
                .Decide(HairpinDefendSnap("LateBrakerBot"), lateStyle, dyn);
            var nSwitch = new ActionConditionedTacticalDriver(defenderId, TacticalVariant.ActionConditionedNeural, neuralModel)
                .Decide(HairpinDefendSnap("SwitchbackBot"), switchStyle, dyn);
            Check(nLate.UsedNeuralModel && nSwitch.UsedNeuralModel, "Phase 4: neural tactical model executed in-domain without fallback");
            Check(nLate.Maneuver == Maneuver.DefendInside && nSwitch.Maneuver == Maneuver.HoldLine,
                  $"Phase 4 demo check (neural): identical hairpin defends against LateBraker ({nLate.Maneuver}: {nLate.Reason}) and holds line against SwitchbackProne ({nSwitch.Maneuver}: {nSwitch.Reason})");
        }
    }

    /// <summary>Weekend wiring (G07/G14/O03): grid fallback, no-time qualifying, active practice ending early, save restore.</summary>
    private static void CheckWeekendFlow()
    {
        QualifyingEntry Q(string n, bool time, bool valid, float s) => new QualifyingEntry { Name = n, HasTime = time, Valid = valid, LapS = s };
        var grid = WeekendFlow.ClassifyGrid(new List<QualifyingEntry>
        {
            Q("A", true, true, 41.2f), Q("B", false, false, 0f), Q("C", true, false, 39.0f), Q("D", true, true, 40.1f), Q("E", true, true, 41.2f),
        });
        Check(string.Join("", grid.ConvertAll(g => g.Name)) == "DAEBC",
              "G14 grid: valid times fastest first (ties keep release order), then no-time/deleted laps in release order");

        // Solo qualifying: AI times are preset from M02 and never depend on the player's lap.
        List<QualifyingEntry> pa = WeekendFlow.PresetAiTimes("W01", "MonzaScaled", 43f, 0.6f, 10), pb = WeekendFlow.PresetAiTimes("W01", "MonzaScaled", 43f, 0.6f, 10);
        bool same = pa.Count == 10, sane = true;
        for (int i = 0; i < pa.Count; i++) { same &= pa[i].Name == pb[i].Name && pa[i].LapS == pb[i].LapS; sane &= pa[i].HasTime && pa[i].Valid && float.IsFinite(pa[i].LapS) && pa[i].LapS > 20f; }
        float Mean(List<QualifyingEntry> l) { float m = 0f; foreach (QualifyingEntry q in l) m += q.LapS; return m / l.Count; }
        Check(same && sane && Mean(WeekendFlow.PresetAiTimes("W01", "MonzaScaled", 43f, 0.9f, 10)) < Mean(pa),
              "preset AI qualifying times: deterministic per weekend, finite, faster at a higher locked difficulty");
        CalibratedAIPaceModel.QueryResult hq = new CalibratedAIPaceModel(null).Predict("HanoiScaled", 0.5f, false, 76f);
        Check(!hq.Supported && Mathf.Abs(hq.ExpectedLapTimeS - 71.70f) < 0.01f,
              "M02 on a circuit without a table uses its measured PaceSweep laps, still marked unsupported");
        Check(Mathf.Abs(new CalibratedAIPaceModel(null).DifficultyForTargetLapTime("HanoiScaled", 71.70f, false, 76f) - 0.5f) < 0.01f,
              "M02 inverse on a measured PaceSweep returns the swept difficulty");
        var solo = new List<QualifyingEntry>(pa) { new QualifyingEntry { Name = "P", IsPlayer = true, HasTime = false } };
        Check(WeekendFlow.ClassifyGrid(solo)[10].IsPlayer, "solo qualifying: a player with no time starts behind every preset AI time");

        var wk = new WeekendSessionController("W02", "MonzaScaled", 43.0f, ChallengeMode.CompetitiveSeason);
        Check(wk.StartCurrentPractice("run1") && wk.Stage == WeekendStage.FP1Active, "FP1 starts");
        var clean = new LapSummary { ObservationId = "W02-FP1-L2", TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = 2, RawLapTimeS = 44f, ReferenceLapTimeS = 43f, Quality = ObservationQuality.Clean };
        wk.QualityGate.TryAddLap(clean);
        Check(wk.FinalizeActivePractice(true, true, "ended_by_player", "end1") && !wk.FinalizeActivePractice(true, true, "ended_by_player", "end1"),
              "ending active practice early advances once");
        SessionRecord fp1 = wk.GetRecord(SessionType.FP1);
        Check(fp1.Status == SessionStatus.EndedEarly && fp1.ValidLapCount == 1 && fp1.HasIncompleteLap && wk.QualityGate.Laps.Count == 1,
              "EndedEarly keeps the valid lap and records the unfinished one without a time");

        // Save restore: an interrupted session restarts, the evidence and the lock survive.
        var restored = new WeekendSessionController("W02", "MonzaScaled", 43.0f, ChallengeMode.CompetitiveSeason);
        restored.Restore(WeekendStage.FP2Active, wk.Records, wk.QualityGate.Laps, false, 0f, default);
        Check(restored.Stage == WeekendStage.FP2Menu && restored.GetRecord(SessionType.FP1).Status == SessionStatus.EndedEarly
              && restored.QualityGate.Laps.Count == 1, "reload mid-FP2 restarts FP2 and keeps FP1's status and laps");
        var locked = new WeekendSessionController("W03", "MonzaScaled", 43.0f, ChallengeMode.CompetitiveSeason);
        locked.Restore(WeekendStage.RaceActive, new SessionRecord[0], new LapSummary[0], true, 0.8f, default);
        Check(locked.Stage == WeekendStage.QualifyingReview && locked.Policy.CompetitiveLockActive && Mathf.Approximately(locked.Policy.AcceptedDifficulty, 0.8f),
              "reload mid-race goes back to the qualifying review with the same locked difficulty");

        // No qualifying time: missing, not a fabricated lap; the lock stays.
        var nq = new WeekendSessionController("W04", "MonzaScaled", 43.0f, ChallengeMode.CompetitiveSeason);
        nq.SkipRemainingPractice(false, "s");
        nq.ConfirmDifficultyAndBeginQualifying(0.5f, null, 1f);
        QualifyingReviewResult none = nq.CompleteQualifying(new LapSummary { ObservationId = "q", SourceSession = SessionType.Qualifying, Quality = ObservationQuality.Missing, RawLapTimeS = float.NaN }, 43f);
        Check(!none.ObservationAccepted && none.LockPreserved && nq.QualityGate.Laps.Count == 0 && nq.Stage == WeekendStage.QualifyingReview,
              "no-time qualifying adds no evidence and keeps the lock");
    }

    /// <summary>Phase 5-6 checks: skippable practice, sector deduplication, competitive lock, qualifying review, M02/M03, MPC, and personalization.</summary>
    private static void CheckPolicyAndAdaptationPipeline()
    {
        // 1. All-practice-skipped + idempotent skip tokens + PreQualifyingReview + Competitive Lock + Qualifying Review.
        var wk = new WeekendSessionController("W01", "MonzaScaled", 43.0f, ChallengeMode.CompetitiveSeason);
        Check(wk.SkipCurrentPractice("tok-fp1") && !wk.SkipCurrentPractice("tok-fp1"), "idempotent skip token cannot advance twice");
        Check(wk.GetRecord(SessionType.FP1).Status == SessionStatus.Skipped && wk.Stage == WeekendStage.FP2Menu, "skip FP1 opens FP2");
        Check(wk.SkipRemainingPractice(false, "tok-skip-all") && wk.Stage == WeekendStage.PreQualifyingReview, "skip remaining practice opens PreQualifyingReview");
        Check(wk.GetRecord(SessionType.FP2).Status == SessionStatus.Skipped && wk.GetRecord(SessionType.FP3).Status == SessionStatus.Skipped, "FP2 & FP3 marked Skipped");
        Check(wk.LastEvidence.ColdStart && wk.LastEvidence.Source == EvidenceSourceKind.ManualOrDefaultColdStart, "all practice skipped yields valid cold-start fallback");

        Check(wk.ConfirmDifficultyAndBeginQualifying(0.70f, null, 10f) && wk.Policy.CompetitiveLockActive, "confirmation locks competitive difficulty");
        // Strong qualifying performance updates single-lap profile but NEVER writes race difficulty!
        var fastQuali = new LapSummary
        {
            ObservationId = "q1", TrackId = "MonzaScaled", SourceSession = SessionType.Qualifying, LapIndex = 1,
            RawLapTimeS = 39.5f, ReferenceLapTimeS = 43.0f, Quality = ObservationQuality.Clean
        };
        QualifyingReviewResult qr = wk.CompleteQualifying(fastQuali, 43.5f);
        Check(qr.ObservationAccepted && qr.PracticeQualifyingMismatch && qr.LockPreserved && Mathf.Approximately(wk.Policy.AcceptedDifficulty, 0.70f),
              "strong qualifying flags mismatch and updates single-lap profile while preserving competitive lock");

        Check(wk.BeginRace(5), "race starts after qualifying review");
        // Attempt to change difficulty during locked competitive race -> MUST be held/rejected by both Governor and Applier!
        var lockedProposal = new AdaptationProposal
        {
            ProposalId = "P-LOCK", SessionId = wk.Policy.SessionId, PolicyVersion = wk.Policy.PolicyVersion,
            CurrentDifficulty = 0.70f, ProposedDifficulty = 0.85f, EffectiveEvidenceCount = 5f, Uncertainty = 0.02f,
            CalibrationSupported = true, IsPlayerLapBoundary = true, ExpiryTimeS = 100f, Source = "MPCChallengePlanner"
        };
        ApprovedDifficultyConfig lockedEval = wk.Governor.Evaluate(lockedProposal, wk.Policy.Snapshot(), 20f);
        Check(lockedEval.Outcome == GovernorOutcome.Held && lockedEval.ReasonCode == FairnessReasonCodes.LockedCompetitiveSession,
              "FairnessGovernor holds proposals during locked competitive race");
        Check(!wk.Applier.TryApply(lockedEval, null, 20f, out _), "DifficultyConfigApplier refuses locked race writes");
        Check(wk.CompleteRace("tok-finish") && !wk.CompleteRace("tok-finish") && wk.Stage == WeekendStage.WeekendComplete
              && wk.GetRecord(SessionType.Race).Status == SessionStatus.Completed, "race completion ends the weekend once");
        CheckWeekendFlow();

        // 2. Partial practice + sector deduplication + no fabricated incomplete laps.
        var gate = new ObservationQualityGate();
        var s1 = new SectorSummary { ObservationId = "s1", TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = 1, SectorIndex = 0, RawTimeS = 14f, ReferenceSectorTimeS = 14.3f, Quality = ObservationQuality.Clean };
        Check(gate.TryAddSector(s1) && !gate.TryAddSector(s1) && gate.StandaloneSectors.Count == 1, "sector added once");
        var lap1 = new LapSummary { ObservationId = "l1", TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = 1, RawLapTimeS = 42.5f, ReferenceLapTimeS = 43.0f, Quality = ObservationQuality.Clean };
        Check(gate.TryAddLap(lap1) && gate.StandaloneSectors.Count == 0 && gate.Laps.Count == 1, "completed lap deduplicates its sectors");
        var incomplete = new LapSummary { ObservationId = "l2", TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = 2, RawLapTimeS = 15f, ReferenceLapTimeS = 43.0f, Quality = ObservationQuality.Incomplete };
        Check(!gate.TryAddLap(incomplete) && gate.Laps.Count == 1, "incomplete lap is never fabricated into a full lap");

        // 3. AdaptiveTraining mode: stale policy version rejected, incident hold enforced, live step clamped to <= 0.02, closing-race freeze enforced.
        var trainPolicy = new ChallengePolicyService();
        trainPolicy.ConfigureMode(ChallengeMode.AdaptiveTraining);
        trainPolicy.ConfirmAndLockPreQualifying(0.50f);
        trainPolicy.BeginSession(SessionType.Race, "T-Race", 6);
        var gov = new FairnessGovernor();
        var app = new DifficultyConfigApplier(trainPolicy);

        // Stale policy version rejected
        var stale = new AdaptationProposal { ProposalId = "stale", SessionId = "T-Race", PolicyVersion = trainPolicy.PolicyVersion - 1, ProposedDifficulty = 0.52f, EffectiveEvidenceCount = 4f, Uncertainty = 0.03f, CalibrationSupported = true, IsPlayerLapBoundary = true, ExpiryTimeS = 100f };
        Check(gov.Evaluate(stale, trainPolicy.Snapshot(), 10f).ReasonCode == FairnessReasonCodes.StalePolicyVersion, "stale policy version rejected");

        // Spin/incident hold blocks adjustment until clean lap
        trainPolicy.RecordPlayerLapCompleted(true);
        var afterSpin = new AdaptationProposal { ProposalId = "spin", SessionId = "T-Race", PolicyVersion = trainPolicy.PolicyVersion, ProposedDifficulty = 0.48f, EffectiveEvidenceCount = 4f, Uncertainty = 0.03f, CalibrationSupported = true, IsPlayerLapBoundary = true, ExpiryTimeS = 100f };
        Check(gov.Evaluate(afterSpin, trainPolicy.Snapshot(), 15f).ReasonCode == FairnessReasonCodes.RecentIncident, "spin protection holds difficulty until a clean lap");

        // Subsequent clean lap -> oversized +0.10 jump clamped safely to +0.02
        trainPolicy.RecordPlayerLapCompleted(false);
        var bigStep = new AdaptationProposal { ProposalId = "big", SessionId = "T-Race", PolicyVersion = trainPolicy.PolicyVersion, ProposedDifficulty = 0.60f, EffectiveEvidenceCount = 4f, Uncertainty = 0.03f, CalibrationSupported = true, IsPlayerLapBoundary = true, ExpiryTimeS = 100f };
        ApprovedDifficultyConfig clamped = gov.Evaluate(bigStep, trainPolicy.Snapshot(), 20f);
        Check(clamped.Outcome == GovernorOutcome.ClampedAndApproved && Mathf.Approximately(clamped.ApprovedDifficulty, 0.52f), "oversized live step clamped to 0.02");
        Check(app.TryApply(clamped, null, 20f, out _) && Mathf.Approximately(trainPolicy.AcceptedDifficulty, 0.52f), "approved live step applied");

        // Cooldown active immediately on next lap
        trainPolicy.RecordPlayerLapCompleted(false);
        Check(gov.Evaluate(bigStep, trainPolicy.Snapshot(), 25f).ReasonCode == FairnessReasonCodes.CooldownActive, "2-lap cooldown enforced");

        // 4. M03 AnalyticalTransitionModel never increments real evidence on imagined rollouts + Phase 6 personalization shrinkage.
        var est = new PlayerProfileEstimator();
        est.IngestLap(lap1);
        est.UpdatePersonalizationCorrection("MonzaScaled", 41.5f, 43.0f);
        Check(est.Profile.GetTrackCorrectionS("MonzaScaled") < 0f && Mathf.Abs(est.Profile.GetTrackCorrectionS("MonzaScaled")) < 1.5f,
              "Phase 6 runtime personalization applies bounded shrunk additive correction");

        var m02 = new CalibratedAIPaceModel(null);
        var fState = MPCChallengePlanner.BuildForecastState("MonzaScaled", 43.0f, est.Profile, CalibrationEvidenceResolver.Resolve("MonzaScaled", gate, est.Profile), false, false, 3, 1.0f);
        var featScratch = new float[PlayerPaceEnsembleModel.FeatureCount];
        var nextPaceScratch = new float[5];
        var nextRealScratch = new float[5];
        var nextPredScratch = new float[5];
        AnalyticalTransitionModel.StepOutput stepOut = AnalyticalTransitionModel.Step(fState, 0.6f, null, m02, featScratch, nextPaceScratch, nextRealScratch, nextPredScratch);
        Check(Mathf.Approximately(stepOut.NextState.RealEvidenceCount, fState.RealEvidenceCount) && stepOut.NextState.RecentPredictedMask[0] == 1f && stepOut.NextState.RecentRealMask[0] == 0f,
              "M03 rollout marks predicted mask and never increments real evidence count");

        // 5. Recency-weighted PlayerStyleEstimator: mid-race style reversal, stint decay, and immutable safety prior floor.
        var recencyEst = new PlayerStyleEstimator();
        for (int i = 0; i < 8; i++) recencyEst.RecordObservedEncounter("Shifter", false, OpponentResponse.LateBrake);
        OpponentStyleEstimate beforeShift = recencyEst.Estimate("Shifter", false);
        Check(beforeShift.PLateBrake > beforeShift.PSwitchback, "PlayerStyleEstimator learns initial LateBrake tendency");
        for (int i = 0; i < 14; i++) recencyEst.RecordObservedEncounter("Shifter", false, OpponentResponse.Switchback);
        OpponentStyleEstimate afterShift = recencyEst.Estimate("Shifter", false);
        Check(afterShift.PSwitchback > afterShift.PLateBrake,
              $"PlayerStyleEstimator recency weighting adapts to mid-race style reversal (Switch={afterShift.PSwitchback:F2} vs Late={afterShift.PLateBrake:F2})");
        float suppBefore = recencyEst.GetEffectiveSupport("Shifter", false);
        recencyEst.ApplyStintDecay(0.5f);
        float suppAfter = recencyEst.GetEffectiveSupport("Shifter", false);
        Check(suppAfter < suppBefore * 0.6f && suppAfter > 0f, "PlayerStyleEstimator.ApplyStintDecay decays evidence cleanly");
        for (int i = 0; i < 40; i++) recencyEst.RecordObservedEncounter("PureHold", false, OpponentResponse.HoldLine);
        OpponentStyleEstimate floorEst = recencyEst.Estimate("PureHold", false);
        Check(floorEst.PDefendInside > 0.01f && floorEst.PLateBrake > 0.01f && floorEst.PSwitchback > 0.01f && floorEst.PYieldBackOut > 0.01f,
              "PlayerStyleEstimator immutable safety prior floor prevents zeroed reaction probabilities");
        recencyEst.Estimate("Shifter", false);
        long styleMemBefore = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
        for (int i = 0; i < 200; i++) recencyEst.Estimate("Shifter", false);
        long styleMemDelta = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() - styleMemBefore;
        Check(styleMemDelta <= 0, $"PlayerStyleEstimator.Estimate allocates 0 GC bytes (delta={styleMemDelta} B over 200 calls)");

        // 6. CalibratedAIPaceModel exact piecewise-linear inverse + MPCChallengePlanner epistemic caution & fine optimization.
        var synthAsset = new CalibratedPaceTableAsset
        {
            schema_version = 1,
            driver_version = "test",
            tables = new[]
            {
                new TrackPaceTable
                {
                    track_id = "MonzaScaled", driver_version = "test", traffic_mode = "clean_air",
                    reference_lap_s = 43.0f, min_supported_difficulty = 0f, max_supported_difficulty = 1f,
                    entries = new[]
                    {
                        new PaceTableEntry { difficulty = 0.0f, expected_lap_s = 48.0f, std_lap_s = 0.30f, sample_count = 10 },
                        new PaceTableEntry { difficulty = 0.5f, expected_lap_s = 43.0f, std_lap_s = 0.25f, sample_count = 10 },
                        new PaceTableEntry { difficulty = 1.0f, expected_lap_s = 40.0f, std_lap_s = 0.20f, sample_count = 10 },
                    },
                },
            },
        };
        var calM02 = new CalibratedAIPaceModel(synthAsset);
        float invD = calM02.DifficultyForTargetLapTime("MonzaScaled", 41.5f, false, 43.0f);
        float rtLap = calM02.Predict("MonzaScaled", invD, false, 43.0f).ExpectedLapTimeS;
        Check(Mathf.Abs(invD - 0.75f) < 1e-3f && Mathf.Abs(rtLap - 41.5f) < 1e-2f,
              $"CalibratedAIPaceModel.DifficultyForTargetLapTime exact piecewise inverse (d={invD:F4}, lap={rtLap:F3}s)");

        float cLow = MPCChallengePlanner.ComputeEpistemicCaution(0.005f, 0.8f);
        float cMid = MPCChallengePlanner.ComputeEpistemicCaution(0.03f, 2.0f);
        float cHi = MPCChallengePlanner.ComputeEpistemicCaution(0.06f, 3.5f);
        Check(cLow >= 0f && cLow < cMid && cMid < cHi && Mathf.Approximately(cHi, 1f)
              && Mathf.Approximately(MPCChallengePlanner.ComputeEpistemicCaution(float.NaN, 1f), 1f),
              $"MPCChallengePlanner.ComputeEpistemicCaution is monotonic in [0,1] and guards NaN ({cLow:F2} < {cMid:F2} < {cHi:F2})");

        ModelRegistry.EnsureLoaded();
        if (ModelRegistry.PaceEnsemble != null && ModelRegistry.CalibratedAIPace != null && ModelRegistry.CalibratedAIPace.HasCalibratedTables)
        {
            var mpc = new MPCChallengePlanner(ModelRegistry.PaceEnsemble, ModelRegistry.CalibratedAIPace);
            var fastEst = new PlayerProfileEstimator();
            var slowEst = new PlayerProfileEstimator();
            for (int l = 1; l <= 4; l++)
            {
                fastEst.IngestLap(new LapSummary { ObservationId = "mf" + l, TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = l, RawLapTimeS = 41.2f, ReferenceLapTimeS = 43.0f, Quality = ObservationQuality.Clean });
                slowEst.IngestLap(new LapSummary { ObservationId = "ms" + l, TrackId = "MonzaScaled", SourceSession = SessionType.FP1, LapIndex = l, RawLapTimeS = 46.2f, ReferenceLapTimeS = 43.0f, Quality = ObservationQuality.Clean });
            }
            var fastEv = new CalibrationEvidence { TrackId = "MonzaScaled", Source = EvidenceSourceKind.CurrentTrackCleanPractice, EstimatedPaceNorm = 41.2f / 43.0f, EffectiveSampleCount = 4f, Uncertainty = 0.05f };
            var slowEv = new CalibrationEvidence { TrackId = "MonzaScaled", Source = EvidenceSourceKind.CurrentTrackCleanPractice, EstimatedPaceNorm = 46.2f / 43.0f, EffectiveSampleCount = 4f, Uncertainty = 0.05f };
            ChallengeContext liveCtx = trainPolicy.Snapshot();

            AdaptationProposal pFast = mpc.ProposeBetweenSession(fastEv, fastEst.Profile, liveCtx, 43.0f, PaceChallengeBand.Matched, 30f);
            AdaptationProposal pSlow = mpc.ProposeBetweenSession(slowEv, slowEst.Profile, liveCtx, 43.0f, PaceChallengeBand.Matched, 30f);
            Check(pFast.ProposedDifficulty > pSlow.ProposedDifficulty + 0.15f && float.IsFinite(mpc.LastObjectiveCost),
                  $"MPCChallengePlanner between-session fine search separates fast ({pFast.ProposedDifficulty:F3}) vs slow ({pSlow.ProposedDifficulty:F3})");

            AdaptationProposal liveStep = mpc.ProposeLiveStep(fastEv, fastEst.Profile, liveCtx, 43.0f, PaceChallengeBand.Matched, false, 0f, 35f);
            Check(Mathf.Abs(liveStep.ProposedDifficulty - liveCtx.AcceptedDifficulty) <= liveCtx.MaxLiveStep + 1e-5f,
                  $"MPCChallengePlanner live step strictly respects MaxLiveStep ({liveStep.ProposedDifficulty:F4} from {liveCtx.AcceptedDifficulty:F4})");

            // Epistemic conservatism: higher epistemic caution gain never makes the step more aggressive.
            var cautiousMpc = new MPCChallengePlanner(ModelRegistry.PaceEnsemble, ModelRegistry.CalibratedAIPace)
            {
                EpistemicConservatismGain = 25f,
                EpistemicStepCautionWeight = 80f,
            };
            AdaptationProposal cautiousStep = cautiousMpc.ProposeLiveStep(fastEv, fastEst.Profile, liveCtx, 43.0f, PaceChallengeBand.Matched, false, 0f, 35f);
            Check(Mathf.Abs(cautiousStep.ProposedDifficulty - liveCtx.AcceptedDifficulty) <= Mathf.Abs(liveStep.ProposedDifficulty - liveCtx.AcceptedDifficulty) + 1e-5f,
                  "MPCChallengePlanner epistemic conservatism reduces or holds step magnitude under uncertainty");
        }
    }

    /// <summary>Phase 4-5 T07 parity check, zero-GC ensemble verification, and smooth epistemic OOD blending.</summary>
    private static void CheckNeuralModelsAndParity()
    {
        ModelRegistry.Reload();
        // Verify graceful fallback when a neural model receives NaN
        var neuralResp = new NeuralTacticalResponseModel(ModelRegistry.TacticalResponseEnsemble);
        var probs = new float[OpponentStyleEstimate.ResponseCount];
        var badSnap = new DuelSnapshot { HasOpponent = true, SelfSpeedMs = float.NaN, GapM = 10f };
        neuralResp.Predict(badSnap, OpponentStyleEstimate.Neutral(), new ManeuverCandidate { Maneuver = Maneuver.HoldLine }, probs, out bool sup);
        Check(!sup && float.IsFinite(probs[0]), "NeuralTacticalResponseModel rejects NaN inputs and falls back safely");

        // Smooth epistemic-uncertainty-aware OOD blending: ComputeOodBlendAlpha + mid-range blend vs >max_epistemic_js fallback.
        Check(NeuralTacticalResponseModel.ComputeOodBlendAlpha(0.02f, 0.05f, 0.25f) == 0f
              && Mathf.Abs(NeuralTacticalResponseModel.ComputeOodBlendAlpha(0.15f, 0.05f, 0.25f) - 0.5f) < 1e-5f
              && NeuralTacticalResponseModel.ComputeOodBlendAlpha(0.30f, 0.05f, 0.25f) == 1f
              && NeuralTacticalResponseModel.ComputeOodBlendAlpha(float.NaN, 0.05f, 0.25f) == 1f,
              "NeuralTacticalResponseModel.ComputeOodBlendAlpha ramps linearly on [low, high] and guards NaN");

        var synthSnap = new DuelSnapshot
        {
            HasOpponent = true, OpponentIsAhead = false, GapM = -10f, SelfSpeedMs = 60f, OpponentSpeedMs = 62f,
            ClosingSpeedMs = 2f, CornerSide = 1f, BrakeInM = 70f, Curvature = 0.01f,
        };
        var synthStyle = OpponentStyleEstimate.Neutral("synth");
        var synthCand = new ManeuverCandidate { Maneuver = Maneuver.DefendInside, TargetSide = 1f };
        var tmplProbs = new float[OpponentStyleEstimate.ResponseCount];
        new TemplateTacticalResponseModel().Predict(synthSnap, synthStyle, synthCand, tmplProbs, out _);

        // Mid-range disagreement (bias=1.6 -> JS ~ 0.159 in (0.05, 0.25)) -> smooth convex blend with supported == true!
        var midEns = new TacticalResponseEnsembleModel(BuildSyntheticTwoMemberManifest(1.6f, 0.05f, 0.25f));
        var midModel = new NeuralTacticalResponseModel(midEns);
        var midProbs = new float[OpponentStyleEstimate.ResponseCount];
        var pureProbs = new float[OpponentStyleEstimate.ResponseCount];
        var feat22 = new float[NeuralTacticalResponseModel.FeatureCount];
        NeuralTacticalResponseModel.EncodeFeatures(synthSnap, synthStyle, synthCand, feat22);
        Check(midEns.PredictIfSupported(feat22, pureProbs, out float midJs, out _) && midJs > 0.05f && midJs < 0.25f,
              $"Synthetic 2-member mid-disagreement ensemble produces mid-range JS (got {midJs:F4})");
        bool midOk = midModel.Predict(synthSnap, synthStyle, synthCand, midProbs, out bool midSup);
        float midSum = 0f;
        for (int i = 0; i < midProbs.Length; i++) midSum += midProbs[i];
        Check(midOk && midSup && midModel.LastOodBlendAlpha > 0.1f && midModel.LastOodBlendAlpha < 0.9f
              && Mathf.Abs(midSum - 1f) < 1e-4f
              && Mathf.Abs(midProbs[0] - pureProbs[0]) > 1e-3f
              && Mathf.Abs(midProbs[0] - tmplProbs[0]) > 1e-3f,
              $"Smooth epistemic OOD blending blends neural toward template in mid-JS range (js={midModel.LastEpistemicJs:F3}, alpha={midModel.LastOodBlendAlpha:F2})");

        // Extreme disagreement (bias=4.0 -> JS ~ 0.57 >> 0.25) -> full template fallback with supported == false!
        var hiEns = new TacticalResponseEnsembleModel(BuildSyntheticTwoMemberManifest(4.0f, 0.05f, 0.25f));
        var hiModel = new NeuralTacticalResponseModel(hiEns);
        var hiProbs = new float[OpponentStyleEstimate.ResponseCount];
        bool hiOk = hiModel.Predict(synthSnap, synthStyle, synthCand, hiProbs, out bool hiSup);
        Check(!hiOk && !hiSup && Mathf.Approximately(hiModel.LastOodBlendAlpha, 1f) && Mathf.Abs(hiProbs[0] - tmplProbs[0]) < 1e-4f,
              $"High epistemic JS (> max_epistemic_js) triggers full template fallback with supported=false (js={hiModel.LastEpistemicJs:F3})");

        string tacPath = System.IO.Path.Combine(ModelRegistry.ModelsDirectory, ModelRegistry.TacticalResponseFile);
        if (System.IO.File.Exists(tacPath))
        {
            ModelManifest m = ModelRegistry.LoadManifest(tacPath);
            Check(m.epistemic_js_blend_low > 0f && m.epistemic_js_blend_low < m.max_epistemic_js,
                  $"Tactical manifest epistemic_js_blend_low ({m.epistemic_js_blend_low:F4}) must lie in (0, max_epistemic_js={m.max_epistemic_js:F4})");
            bool ok = ModelRegistry.VerifyParity(m, true, 1e-5f, out float err, out string summary);
            Check(ok, $"T07 tactical response parity (<1e-5) FAILED: {summary} (maxErr={err})");
            Debug.Log("[SeamSelfCheck] T07 parity OK: " + summary);

            // Zero-GC hot-path verification for 5x ResSwiGLU tactical ensemble & NeuralTacticalResponseModel
            TacticalResponseEnsembleModel tacEns = ModelRegistry.TacticalResponseEnsemble;
            float[] sampleIn = m.parity_vectors[0].input;
            tacEns.PredictIfSupported(sampleIn, probs, out _, out _);
            neuralResp.Predict(synthSnap, synthStyle, synthCand, probs, out _);
            long memBefore = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            for (int i = 0; i < 200; i++)
            {
                tacEns.PredictIfSupported(sampleIn, probs, out _, out _);
                neuralResp.Predict(synthSnap, synthStyle, synthCand, probs, out _);
            }
            long memDelta = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() - memBefore;
            Check(memDelta <= 0, $"5x Tactical ensemble + NeuralTacticalResponseModel hot path must allocate 0 GC bytes (delta={memDelta} B over 200 calls)");
        }

        string m01Path = System.IO.Path.Combine(ModelRegistry.ModelsDirectory, ModelRegistry.PaceEnsembleFile);
        if (System.IO.File.Exists(m01Path))
        {
            ModelManifest m = ModelRegistry.LoadManifest(m01Path);
            bool ok = ModelRegistry.VerifyParity(m, false, 1e-5f, out float err, out string summary);
            Check(ok, $"T07 M01 pace ensemble parity (<1e-5) FAILED: {summary} (maxErr={err})");
            Debug.Log("[SeamSelfCheck] T07 parity OK: " + summary);

            // Zero-GC hot-path verification for 5x ResSwiGLU M01 pace ensemble
            PlayerPaceEnsembleModel paceEns = ModelRegistry.PaceEnsemble;
            float[] sampleIn = m.parity_vectors[0].input;
            paceEns.Predict(sampleIn);
            long memBefore = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            for (int i = 0; i < 200; i++) paceEns.Predict(sampleIn);
            long memDelta = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() - memBefore;
            Check(memDelta <= 0, $"5x M01 PaceEnsemble hot path must allocate 0 GC bytes (delta={memDelta} B over 200 calls)");
        }
    }

    private static ModelManifest BuildSyntheticTwoMemberManifest(float biasStrength, float lowJs, float maxJs)
    {
        const int inDim = NeuralTacticalResponseModel.FeatureCount;
        const int outDim = OpponentStyleEstimate.ResponseCount;
        var mean = new float[inDim];
        var std = new float[inDim];
        var min = new float[inDim];
        var max = new float[inDim];
        for (int i = 0; i < inDim; i++) { std[i] = 1f; min[i] = -10f; max[i] = 10f; }
        var b0 = new float[outDim];
        var b1 = new float[outDim];
        b0[0] = biasStrength;
        b1[1] = biasStrength;
        return new ModelManifest
        {
            schema_version = 1,
            arch_type = "mlp",
            model_name = "synth_ood_test",
            model_version = "test",
            task = "tactical_response",
            input_dim = inDim,
            output_dim = outDim,
            feature_mean = mean,
            feature_std = std,
            feature_min = min,
            feature_max = max,
            temperature = 1f,
            epistemic_js_blend_low = lowJs,
            max_epistemic_js = maxJs,
            max_mahalanobis_z = 25f,
            members = new[]
            {
                new MlpMemberSpec
                {
                    member_id = "m0",
                    layers = new[] { new DenseLayerSpec { in_dim = inDim, out_dim = outDim, activation = "linear", weights = new float[inDim * outDim], bias = b0 } },
                },
                new MlpMemberSpec
                {
                    member_id = "m1",
                    layers = new[] { new DenseLayerSpec { in_dim = inDim, out_dim = outDim, activation = "linear", weights = new float[inDim * outDim], bias = b1 } },
                },
            },
        };
    }

    /// <summary>Verifies the 2026 F1 22-driver / 11-team roster: unique numbers, unique 3-letter codes, valid teams &amp; style traits.</summary>
    private static void CheckF1Roster()
    {
        var probe = new GameObject("SeamSelfCheck_F1Roster").AddComponent<F1Racing.AI.AIGrid>();
        OpponentIdentity[] grid = probe.identities;
        Object.DestroyImmediate(probe.gameObject);

        Check(grid != null && grid.Length == 22, $"2026 F1 grid must have 22 drivers (got {grid?.Length ?? 0})");
        var nums = new HashSet<int>();
        var codes = new HashSet<string>();
        var teams = new Dictionary<string, int>();
        foreach (OpponentIdentity d in grid)
        {
            Check(!string.IsNullOrWhiteSpace(d.driverName), "driver name must be set");
            Check(d.driverNumber > 0 && nums.Add(d.driverNumber), $"unique positive driver number for {d.driverName} (#{d.driverNumber})");
            Check(!string.IsNullOrWhiteSpace(d.shortCode) && d.shortCode.Length == 3 && codes.Add(d.shortCode), $"unique 3-letter code for {d.driverName} ({d.shortCode})");
            Check(!string.IsNullOrWhiteSpace(d.teamName), $"team name must be set for {d.driverName}");
            teams[d.teamName] = teams.TryGetValue(d.teamName, out int c) ? c + 1 : 1;
            Check(d.aggression >= 0f && d.aggression <= 1f && d.lateBraking >= 0f && d.lateBraking <= 1f
                  && d.defending >= 0f && d.defending <= 1f && d.patience >= 0f && d.patience <= 1f,
                  $"style traits in [0,1] for {d.driverName}");
        }
        Check(teams.Count == 11, $"2026 F1 grid must have 11 teams (got {teams.Count})");
        foreach (var kv in teams)
            Check(kv.Value == 2, $"team {kv.Key} must have exactly 2 drivers (got {kv.Value})");
    }

    private static void CheckSpeedCap()
    {
        const float length = 200f;
        var dist = new float[20];
        var straight = new float[20]; // zero curvature: every point plans vMax
        var caps = new float[20];
        for (int i = 0; i < 20; i++) { dist[i] = i * 10f; caps[i] = i == 5 ? 30f : 100f; }
        SpeedProfile capped = SpeedProfile.Build(dist, straight, length, 50f, 15f, 0.002f, 15f, null, caps);
        Check(Mathf.Approximately(capped.TargetAt(150f), 50f), "a straight plans vMax");
        Check(Mathf.Approximately(capped.TargetAt(50f), 30f) && capped.TargetAt(40f) < 50f, "a steering-lock speed cap lowers that point and is braked for");
        var share = new float[20];
        for (int i = 0; i < 20; i++) share[i] = i == 10 ? 0.5f : 1f;
        SpeedProfile learned = SpeedProfile.Build(dist, straight, length, 50f, 15f, 0.002f, 15f, share, caps);
        Check(Mathf.Approximately(learned.TargetAt(100f), 25f) && Mathf.Approximately(learned.LimitAt(100f), 50f),
              "a learned share lowers the target, not the corner limit it is measured against");
    }

    /// <summary>Power-limited drive, drag top speed, ABS, and one shared physical spec for every car in the open scene.</summary>
    private static void CheckCarPhysics()
    {
        Check(F1CarController.DriveForce(750000f, 0f, 9000f) == 9000f, "drive force is traction-limited from a standstill");
        Check(Mathf.Approximately(F1CarController.DriveForce(750000f, 75f, 1e6f), 10000f), "drive force is P/v at speed");
        float top = F1CarController.PowerLimitedTopSpeed(750000f, 0.5f * 1.225f * 1.4f, 118f) * 3.6f;
        Check(top > 330f && top < 360f, $"750 kW with CdA 1.4 tops out near 345 km/h (got {top:F0})");
        Check(F1CarController.PowerLimitedTopSpeed(750000f, 0.5f * 1.225f * 1.26f, 118f) * 3.6f > top, "less drag (DRS) gives a higher top speed");
        Check(F1CarController.AbsRelease(0.1f) == 0f && F1CarController.AbsRelease(-0.2f) == 0f && F1CarController.AbsRelease(-0.6f) == 1f,
              "ABS leaves a rolling wheel alone and releases a locked one");

        string spec = null;
        foreach (F1CarController car in Object.FindObjectsByType<F1CarController>())
        {
            string key = car.PhysicsSpecKey();
            Check(spec == null || key == spec, $"{car.name} has the same physical spec as the other cars (fairness)");
            spec = key;
        }

        // The visual upgrade (Tools > Car > Upgrade Car Visuals) only swaps meshes: the 5 chassis BoxColliders that set the
        // inertia must keep their unit box, and the template car's tensor must match the value measured before the upgrade.
        foreach (F1CarController car in Object.FindObjectsByType<F1CarController>(FindObjectsInactive.Include))
            foreach (string part in new[] { "Monocoque", "Nosecone", "Sidepod_Left", "Sidepod_Right", "FrontWing_Main" })
            {
                Transform t = car.transform.Find("Chassis_Body/" + part);
                var box = t != null ? t.GetComponent<BoxCollider>() : null;
                Check(box != null && box.size == Vector3.one && box.center == Vector3.zero, $"{car.name}/{part} keeps its unit BoxCollider");
            }
        var blue = GameObject.Find("F1_Car_2_Blue");
        if (blue != null && blue.activeInHierarchy)
            Check(Vector3.Distance(blue.GetComponent<Rigidbody>().inertiaTensor, new Vector3(895.0297f, 1023.2f, 145.1497f)) < 0.05f,
                  $"car inertia tensor unchanged by the visual upgrade (got {blue.GetComponent<Rigidbody>().inertiaTensor:F2})");
    }

    /// <summary>Simplified F1 rules: track-limit strikes, DRS eligibility and zones, jump start, points.</summary>
    private static void CheckRules()
    {
        var limits = new TrackLimitMonitor();
        int strikes = 0;
        foreach (float lat in new[] { 0f, 9.5f, 10.5f, 11f, 10.2f, 9.5f, 8f, 10.6f, -3f, -10.4f })
            if (limits.Step(lat, 9f)) strikes++;
        Check(strikes == 3, $"each excursion past the limit counts once, and only with all four wheels off (got {strikes})");
        Check(RaceRules.PenaltyForStrike(1) == 0f && RaceRules.PenaltyForStrike(3) == 0f && RaceRules.PenaltyForStrike(4) == 5f && RaceRules.PenaltyForStrike(6) == 5f,
              "strikes 1-3 are warnings (3 = black-and-white flag), 4 and later are +5 s each");

        Check(!RaceRules.DrsEligible(1, 0.3f), "no DRS on lap 1");
        Check(RaceRules.DrsEligible(2, 0.9f) && !RaceRules.DrsEligible(2, 1.1f), "DRS when under 1.0 s behind at detection");
        Check(!RaceRules.DrsEligible(3, float.PositiveInfinity) && !RaceRules.DrsEligible(3, float.NaN), "no car ahead: no DRS");
        // Parabolica exit detection (5 m, before StartLine 170 m): arms DRS entering Lap 2 (~2310 m progress), NOT on Lap 1 start (~100 m).
        Check(!RaceRules.DrsEligibleForProgress(100f, 2484f, 0.5f) && RaceRules.DrsEligibleForProgress(2310f, 2484f, 0.5f)
              && !RaceRules.DrsEligibleForProgress(2310f, 2484f, 1.2f), "progress-based DRS arms entering Lap 2 under 1.0 s");
        Check(Mathf.Abs(RaceRules.CrossingFraction(1330f, 1346f, 1338f, 2484f) - 0.5f) < 1e-4f, "sub-frame detection crossing fraction");
        Check(RaceRules.Crossed(1330f, 1345f, 1338f, 2484f) && !RaceRules.Crossed(1340f, 1345f, 1338f, 2484f), "detection line crossing");
        Check(RaceRules.Crossed(2480f, 10f, 5f, 2484f), "detection line crossing over the lap wrap");
        Check(!RaceRules.Crossed(1345f, 1330f, 1338f, 2484f) && !RaceRules.Crossed(100f, 1500f, 1338f, 2484f), "reversing or a reset jump is not a crossing");
        var main = new DrsZone(5f, 113f, 470f);
        Check(RaceRules.InZone(main, 300f, 2484f) && !RaceRules.InZone(main, 600f, 2484f) && !RaceRules.InZone(main, 50f, 2484f), "DRS zone membership");

        Check(RaceRules.PointsFor(1) == 25 && RaceRules.PointsFor(10) == 1 && RaceRules.PointsFor(11) == 0 && RaceRules.PointsFor(0) == 0, "points table");
        Check(RaceRules.JumpStartM > 0f && RaceRules.JumpStartM < 1f, "jump start threshold is under a metre");
        Check(Mathf.Approximately(RaceRules.SlipstreamFactor(0.3f, 0.5f), 0.75f) && RaceRules.SlipstreamFactor(1.4f, 0f) == 0f
              && RaceRules.SlipstreamFactor(0.3f, 3.2f) == 0f && RaceRules.SlipstreamFactor(float.PositiveInfinity, 0f) == 0f,
              "slipstream: strong right behind, none beyond 1.2 s or 2.6 m to the side");
    }

    /// <summary>The scene's track: Monza-sized, no corner tighter than the half-width, sections far enough apart for the run-off.</summary>
    private static void CheckTrack()
    {
        var track = Object.FindAnyObjectByType<F1TrackGenerator>();
        if (track == null) { Debug.LogWarning("[SeamSelfCheck] no F1TrackGenerator in the open scene; track checks skipped"); return; }
        var samples = track.Spline.Samples;
        float length = track.Spline.TotalLength;
        Check(length > 2200f && length < 4000f, $"track is a scaled circuit of 2.2-4 km (Monza and the oval ~2.5 km, Hanoi ~3.7 km; got {length:F0} m)");

        float maxK = 0f;
        foreach (var s in samples) maxK = Mathf.Max(maxK, Mathf.Abs(s.SignedCurvature));
        Check(1f / maxK > track.trackWidth * 0.5f + track.kerbWidth, $"tightest corner radius {1f / maxK:F1} m is wider than the track's half-width plus kerb");

        float barrier = track.trackWidth * 0.5f + track.barrierOffset + track.barrierThickness, closest = float.MaxValue;
        for (int i = 0; i < samples.Count; i += 2)
            for (int j = i + 1; j < samples.Count; j += 2)
            {
                float arc = Mathf.Abs(samples[i].Distance - samples[j].Distance);
                if (Mathf.Min(arc, length - arc) < 150f) continue;
                closest = Mathf.Min(closest, Vector3.Distance(samples[i].Position, samples[j].Position));
            }
        Check(closest > 2f * barrier, $"separate parts of the track are {closest:F0} m apart, more than two barrier distances ({2f * barrier:F0} m)");

        float startM = F1TrackGenerator.StartLineDistance;
        foreach (DrsZone z in RaceRules.Zones)
        {
            Check(z.DetectionM >= 0f && z.EndM < length && z.StartM < z.EndM, "DRS zones lie on the track");
            for (float d = z.StartM; d <= z.EndM; d += 10f)
                Check(Mathf.Abs(track.Spline.GetSampleAtDistance(d).SignedCurvature) < 0.02f, $"DRS zone at {d:F0} m is on a straight, not in a corner");
        }
        // Slot 0 (player) to slot MaxOpponents, 6 m apart (GetStartingGridSlot): every slot on the main straight.
        for (int slot = 0; slot <= RaceSettings.MaxOpponents; slot++)
        {
            float d = startM - 10f - 6f * slot;
            Check(d > 0f && Mathf.Abs(track.Spline.GetSampleAtDistance(d).SignedCurvature) < 0.01f, $"grid slot {slot} ({d:F0} m) is on the main straight");
        }
        var probe = new GameObject("SeamSelfCheck_AIGrid").AddComponent<F1Racing.AI.AIGrid>();
        int ids = probe.identities.Length;
        Object.DestroyImmediate(probe.gameObject);
        Check(ids >= RaceSettings.MaxOpponents, $"{ids} AI identities cover the {RaceSettings.MaxOpponents}-opponent menu cap");
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new System.Exception("[SeamSelfCheck] FAILED: " + what);
    }
}
