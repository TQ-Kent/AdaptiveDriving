using System.Text;
using F1Racing.CameraSystem;
using F1Racing.Race;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// Phase 2 Exit Gate: Tactical Debug View (toggle with T key or menu).
    /// Displays the watched AI driver's live DuelSnapshot, OpponentStyleEstimate posterior and support count,
    /// generated maneuver candidates, weighted opponent-response branches, forecasted margins/risks, rejections,
    /// active commitment, and neural vs template model status. Read-only visual overlay; never affects physics.
    /// </summary>
    public class TacticalDebugView : MonoBehaviour
    {
        private F1ChaseCamera _chase;
        private Texture2D _bg;
        private GUIStyle _title, _mono;

        public static TacticalDebugView Create()
        {
            var go = new GameObject("AI_TacticalDebugView");
            var view = go.AddComponent<TacticalDebugView>();
            foreach (F1ChaseCamera c in FindObjectsByType<F1ChaseCamera>())
                if (!c.isSecondaryCamera) view._chase = c;
            return view;
        }

        private void Update()
        {
            if (GameInput.Down(KeyCode.T))
                RaceSettings.ShowTacticalDebug = !RaceSettings.ShowTacticalDebug;
        }

        private void InitStyles()
        {
            if (_title != null) return;
            _bg = new Texture2D(1, 1);
            _bg.SetPixel(0, 0, new Color(0.03f, 0.05f, 0.09f, 0.86f));
            _bg.Apply();
            _title = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, normal = { textColor = new Color(0.45f, 0.92f, 1f) } };
            _mono = new GUIStyle(GUI.skin.label) { fontSize = 11, normal = { textColor = Color.white }, wordWrap = true };
        }

        private void OnGUI()
        {
            if (!RaceSettings.ShowTacticalDebug) return;
            AIDriver driver = WatchedDriver();
            if (driver == null) return;

            InitStyles();
            const float w = 445f;
            const float h = 340f;
            Rect r = new Rect(Screen.width - w - 14f, 14f, w, h);
            GUI.DrawTexture(r, _bg);

            var sb = new StringBuilder(512);
            ManeuverPlan plan = driver.LastTacticalPlan;
            OpponentIdentity id = driver.Identity;
            sb.AppendLine($"#{id.driverNumber} {id.driverName} ({id.shortCode} · {id.teamName})  Mode: {driver.TacticalMode}");
            sb.AppendLine($"Traits: agg={id.aggression:F2} late={id.lateBraking:F2} def={id.defending:F2} pat={id.patience:F2} (T: hide)");
            if (plan == null)
            {
                sb.AppendLine("No action-conditioned duel snapshot yet (scripted/calm/clear road).");
            }
            else
            {
                DuelSnapshot s = plan.Snapshot;
                OpponentStyleEstimate st = plan.Style;
                string modelTag = plan.UsedFallback ? "FALLBACK" : plan.UsedNeuralModel ? "NEURAL MLP" : "TEMPLATE";
                sb.AppendLine($"Decision: {plan.Maneuver}  side={plan.TargetSide:+0;-0;0}  late={plan.LateBraking}  [{modelTag}]");
                sb.AppendLine($"Duel: opp={(string.IsNullOrEmpty(s.OpponentId) ? "-" : s.OpponentId)} ({(s.OpponentIsAhead ? "AHEAD" : "BEHIND")}) gap={s.GapM:+0.0;-0.0}m dv={s.ClosingSpeedMs:+0.0;-0.0}m/s traffic={s.NearbyTrafficCount}");
                sb.AppendLine($"Corner: side={s.CornerSide:+0;-0;0} brakeIn={s.BrakeInM:F0}m  v={s.SelfSpeedMs * 3.6f:F0}km/h");
                sb.AppendLine($"Style (n={st.SupportCount}, unc={st.Uncertainty:F2}{(st.IsNeutralPrior ? ", prior" : "")}): " +
                              $"H={st.PHoldLine:P0} D={st.PDefendInside:P0} L={st.PLateBrake:P0} S={st.PSwitchback:P0} Y={st.PYieldBackOut:P0}");
                sb.AppendLine("Candidates:");
                for (int i = 0; i < plan.Candidates.Count; i++)
                {
                    CandidateForecast cf = plan.Candidates[i];
                    if (!cf.Feasible)
                    {
                        sb.AppendLine($"  - {cf.Candidate.Maneuver}({cf.Candidate.TargetSide:+0;-0;0}) REJECTED: {cf.RejectReason}");
                    }
                    else
                    {
                        sb.AppendLine($"  - {cf.Candidate.Maneuver}({cf.Candidate.TargetSide:+0;-0;0}) E[margin]={cf.ExpectedMarginS:+0.00;-0.00}s risk={cf.ExpectedRisk:F2} clr={cf.MinClearanceAcrossBranchesM:F1}m U={cf.UtilityScore:+0.00;-0.00}");
                        if (cf.Branches.Count > 0)
                        {
                            sb.Append("      branches: ");
                            for (int b = 0; b < cf.Branches.Count; b++)
                            {
                                ResponseBranchForecast br = cf.Branches[b];
                                if (br.Weight < 0.08f) continue;
                                sb.Append($"{ShortResp(br.Response)}({br.Weight:P0}:{br.ExitMarginS:+0.00;-0.00}s) ");
                            }
                            sb.AppendLine();
                        }
                    }
                }
                if (!string.IsNullOrEmpty(plan.AbortReason))
                    sb.AppendLine($"Abort: {plan.AbortReason}");
            }

            GUI.Label(new Rect(r.x + 10f, r.y + 8f, w - 20f, 22f), "D04 TACTICAL WORLD MODEL DEBUG", _title);
            GUI.Label(new Rect(r.x + 10f, r.y + 32f, w - 20f, h - 40f), sb.ToString(), _mono);
        }

        private AIDriver WatchedDriver()
        {
            if (_chase != null && _chase.ActiveTarget != null)
            {
                var d = _chase.ActiveTarget.GetComponent<AIDriver>();
                if (d != null) return d;
            }
            return FindAnyObjectByType<AIDriver>();
        }

        private static string ShortResp(OpponentResponse r) => r switch
        {
            OpponentResponse.HoldLine => "Hold",
            OpponentResponse.DefendInside => "Def",
            OpponentResponse.LateBrake => "Late",
            OpponentResponse.Switchback => "SwB",
            OpponentResponse.YieldBackOut => "Yld",
            _ => "?",
        };
    }
}
