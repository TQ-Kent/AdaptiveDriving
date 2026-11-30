using System.Threading.Tasks;
using F1Racing.Race;
using F1Racing.Track;
using F1Racing.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class TrackSwitchE2E
{
    static async Task<string> Wait(string scene)
    {
        for (int i = 0; i < 200; i++)
        {
            await Task.Delay(100);
            if (SceneManager.GetActiveScene().name == scene && Object.FindAnyObjectByType<RaceManager>() != null) return scene;
        }
        return "TIMEOUT " + scene;
    }

    public static async Task<string> Run()
    {
        var log = new System.Text.StringBuilder();
        WeekendFlow.DeleteSave();
        foreach (var t in new[] { TrackLayout.Hanoi, TrackLayout.Oval, TrackLayout.Monza })
        {
            GameModeManager.SelectTrack(t);
            string s = await Wait(TrackLayouts.Get(t).Scene);
            log.Append($"{t}: scene={s} active={F1TrackGenerator.Active.Id} startLine={F1TrackGenerator.StartLineDistance} zones={RaceRules.Zones.Length} lap={Object.FindAnyObjectByType<F1TrackGenerator>().Spline.TotalLength:F0}\n");
        }
        // A weekend at Hanoi, then continue it from Monza: the save brings the player back to Hanoi.
        GameModeManager.SelectTrack(TrackLayout.Hanoi);
        await Wait("HanoiCircuitScene");
        log.Append($"new weekend={WeekendFlow.NewWeekend()} track={WeekendFlow.TrackId} ref={WeekendFlow.TrackRefLapS}\n");
        GameModeManager.ReloadScene();
        await Wait("HanoiCircuitScene");
        WeekendFlow.Leave();
        GameModeManager.SelectTrack(TrackLayout.Monza);
        await Wait("F1CircuitScene");
        log.Append($"load={WeekendFlow.Load()} selected={RaceSettings.Track} track={WeekendFlow.TrackId}\n");
        GameModeManager.ReloadScene();
        log.Append("continue opens: ").Append(await Wait("HanoiCircuitScene")).Append('\n');
        WeekendFlow.Leave();
        WeekendFlow.DeleteSave();
        return log.ToString();
    }
}
