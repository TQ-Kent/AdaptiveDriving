using F1Racing.AI.Driving;
using F1Racing.CameraSystem;
using F1Racing.Race;
using F1Racing.Vehicle;
using UnityEngine;
using T = F1Racing.UI.RaceTheme;

namespace F1Racing.UI
{
    /// <summary>
    /// Speed / gear / RPM / DRS dash for the driven or watched car (bottom right) and the controls strip. Visual only.
    /// </summary>
    public class F1RaceHUD : MonoBehaviour
    {
        public F1CarController car1;
        public F1CarController car2;
        public F1ChaseCamera mainChaseCamera;

        private RaceManager _race;
        private GUIStyle _hint;

        private void OnGUI()
        {
            T.Init();
            if (_race == null) _race = FindAnyObjectByType<RaceManager>();
            if (_race != null && (_race.Phase == RacePhase.Menu || _race.Session == SessionMode.WeekendHub)) return; // menus own the screen

            Rect main = new Rect(Screen.width - 286f, Screen.height - 156f, 270f, 140f);
            if (car1 != null && car1.isActiveAndEnabled)
                DrawDash(main, car1, "YOU");
            else if (mainChaseCamera != null && mainChaseCamera.ActiveTarget != null) // AI-only race
                DrawDash(main, mainChaseCamera.ActiveTarget, "WATCHING");

            if (car2 != null && !GameModeManager.AIOpponents) // with AI on, car 2 is an AI opponent
                DrawDash(new Rect(Screen.width - 572f, Screen.height - 156f, 270f, 140f), car2, "P2 · ARROWS");

            string cam = mainChaseCamera != null && mainChaseCamera.IsSplitScreen ? "split screen (V)" : "V view";
            string fun = GameModeManager.FunMode ? " · M model · F front cam · B boxes" : "";
            GUI.Label(new Rect(290f, Screen.height - 30f, Screen.width - 290f - 350f, 22f),
                $"Esc pause · {cam} · P first person · R reset · N map · L line{fun}", _hint ??= new GUIStyle(T.SmallCenter) { wordWrap = false });
        }

        private static void DrawDash(Rect r, F1CarController car, string subtitle)
        {
            T.Panel(r);
            var ai = car.GetComponent<AIDriver>();
            string title = ai != null && ai.Identity.driverNumber > 0 ? $"#{ai.Identity.driverNumber} {ai.Identity.driverName}" : car.carName;
            T.Fill(new Rect(r.x, r.y + 3f, 4f, r.height - 3f), CarLivery.ColorOf(car));
            GUI.Label(new Rect(r.x + 14f, r.y + 8f, r.width - 90f, 20f), title, T.Body);
            GUI.Label(new Rect(r.xMax - 90f, r.y + 8f, 80f, 20f), subtitle, new GUIStyle(T.Small) { alignment = TextAnchor.MiddleRight, wordWrap = false });

            GUI.Label(new Rect(r.x + 14f, r.y + 32f, 150f, 52f), Mathf.RoundToInt(car.CurrentSpeedKmh).ToString(), new GUIStyle(T.H1) { fontSize = 48 });
            GUI.Label(new Rect(r.x + 14f, r.y + 80f, 80f, 18f), "KM/H", T.Small);
            Rect gear = new Rect(r.xMax - 74f, r.y + 34f, 60f, 60f);
            T.Fill(gear, T.BgLight);
            GUI.Label(gear, car.CurrentGear.ToString(), new GUIStyle(T.H1) { fontSize = 40, alignment = TextAnchor.MiddleCenter });

            // RPM bar: green -> red near the limiter.
            float rpm = Mathf.InverseLerp(3800f, 13800f, car.CurrentRpm);
            Rect bar = new Rect(r.x + 14f, r.y + 104f, r.width - 28f, 8f);
            T.Fill(bar, T.BgLight);
            T.Fill(new Rect(bar.x, bar.y, bar.width * rpm, bar.height), rpm > 0.9f ? T.Accent : rpm > 0.75f ? T.Yellow : T.Green);

            bool drs = car.IsDrsActive || car.DrsAllowed;
            Rect chip = new Rect(r.x + 14f, r.y + 116f, 64f, 18f);
            T.Fill(chip, car.IsDrsActive ? T.Green : drs ? new Color(0.1f, 0.45f, 0.2f) : T.BgLight);
            T.Label(chip, "DRS", T.Tag, drs ? Color.white : T.Muted);
            if (car.IsBraking)
            {
                Rect br = new Rect(r.x + 84f, r.y + 116f, 64f, 18f);
                T.Fill(br, T.Accent);
                GUI.Label(br, "BRAKE", T.Tag);
            }
        }
    }
}
