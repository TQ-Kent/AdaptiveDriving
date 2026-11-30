using System.IO;
using System.Threading.Tasks;
using F1Racing.Race;
using F1Racing.UI;
using F1Racing.Vehicle;
using UnityEngine;
using UnityEngine.SceneManagement;

// Play mode: new weekend -> skip practice -> confirm 0.6 -> solo flying-lap qualifying:
// checks the countdown hold, then drives straight at full throttle to see the timed lap start at the line.
// The lap itself is never completed (no driver), so the session ends on its time limit at x8 speed: player gets no time.
// Backs up and restores the user's weekend save.
public static class QualiE2E
{
    static async Task<RaceManager> Wait(SessionMode mode)
    {
        for (int i = 0; i < 300; i++)
        {
            await Task.Delay(100);
            RaceManager rm = Object.FindAnyObjectByType<RaceManager>();
            if (rm != null && rm.Session == mode && !WeekendFlow.TransitionPending) return rm;
        }
        return null;
    }

    public static Task<string> Hanoi() => Run(1);
    public static Task<string> Oval() => Run(2);
    public static async Task<string> Run(int track)
    {
        var log = new System.Text.StringBuilder();
        string bak = WeekendFlow.SavePath + ".e2ebak";
        if (File.Exists(WeekendFlow.SavePath)) File.Copy(WeekendFlow.SavePath, bak, true);
        try
        {
            var layout = (F1Racing.Track.TrackLayout)track;
            string scene = F1Racing.Track.TrackLayouts.Get(layout).Scene;
            GameModeManager.SelectTrack(layout);
            for (int i = 0; i < 200 && (SceneManager.GetActiveScene().name != scene || Object.FindAnyObjectByType<RaceManager>() == null); i++) await Task.Delay(100);
            await Task.Delay(500);
            log.Append($"scene={SceneManager.GetActiveScene().name} new={WeekendFlow.NewWeekend()}\n");
            GameModeManager.ReloadScene();
            await Wait(SessionMode.WeekendHub);
            WeekendFlow.SkipRemainingPractice();
            GameModeManager.ReloadScene();
            await Wait(SessionMode.WeekendHub);
            log.Append($"confirm={WeekendFlow.ConfirmDifficulty(0.6f)}\n");
            GameModeManager.ReloadScene();
            RaceManager rm = await Wait(SessionMode.Qualifying);
            if (rm == null) return log.Append("TIMEOUT waiting for qualifying").ToString();
            F1CarController car = rm.Player.Car;
            Vector3 p0 = car.transform.position;
            log.Append($"quali: cars={Object.FindObjectsByType<F1CarController>().Length} presets={rm.PresetAiTimes.Count} countdown={rm.QualiCountdownS:F1}s " +
                       $"held={car.ExternalControl} lapDist={rm.Player.Progress.LapDistance:F0}/{Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>().Spline.TotalLength:F0} flying={rm.QualiFlying}\n");
            await Task.Delay(1500);
            log.Append($"mid-countdown: left={rm.QualiCountdownS:F1}s moved={(car.transform.position - p0).magnitude:F2} m held={car.ExternalControl}\n");
            while (rm.QualiCountdownS > 0f) await Task.Delay(50);
            await Task.Delay(200);
            log.Append($"after GO: held={car.ExternalControl}\n");
            car.ExternalControl = true; // stand-in for the keyboard: straight, full throttle until the line
            float speedAtLine = 0f;
            for (int i = 0; i < 1500 && !rm.QualiFlying; i++)
            {
                var sp = Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>().Spline;
                float d = sp.Samples[sp.FindNearestSampleIndex(car.transform.position)].Distance;
                Vector3 local = car.transform.InverseTransformPoint(sp.GetSampleAtDistance(Mathf.Repeat(d + 20f, sp.TotalLength)).Position);
                float kmh = car.GetComponent<Rigidbody>().linearVelocity.magnitude * 3.6f;
                car.Command = new VehicleCommand { Steer = Mathf.Clamp(Mathf.Atan2(local.x, local.z) / 0.5f, -1f, 1f),
                                                   Throttle = kmh < 180f ? 1f : 0f, Brake = kmh > 200f ? 0.6f : 0f };
                speedAtLine = car.GetComponent<Rigidbody>().linearVelocity.magnitude * 3.6f;
                await Task.Delay(20);
            }
            log.Append($"flying={rm.QualiFlying} at race t={rm.RaceTime:F2}s lapStart={rm.Player.LapStartTime:F2} speed at line={speedAtLine:F0} km/h laps={rm.Player.Progress.Laps}\n");
            car.Command = new VehicleCommand { Brake = 1f };
            Time.timeScale = 8f;
            for (int i = 0; i < 600 && rm.Phase != RacePhase.Finished; i++) await Task.Delay(100);
            Time.timeScale = 1f;
            var g = WeekendFlow.Grid;
            log.Append($"finished={rm.Phase == RacePhase.Finished} stage={WeekendFlow.Wk.Stage} grid={g.Count} lastIsPlayer={(g.Count > 0 && g[g.Count - 1].IsPlayer)} " +
                       $"locked={WeekendFlow.Wk.Policy.CompetitiveLockActive} diff={WeekendFlow.Wk.Policy.AcceptedDifficulty:F2}\n");
            return log.ToString();
        }
        finally
        {
            Time.timeScale = 1f;
            WeekendFlow.Leave();
            WeekendFlow.DeleteSave();
            if (File.Exists(bak)) { File.Copy(bak, WeekendFlow.SavePath, true); File.Delete(bak); }
        }
    }
}
