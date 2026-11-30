using System.Collections.Generic;
using System.Text;
using F1Racing.AI.Models;
using F1Racing.CameraSystem;
using F1Racing.Race;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// Phase 2-4 Tactical Debug View (toggle with T key or menu).
    /// Displays the watched AI driver's live DuelSnapshot, epistemic JS uncertainty &amp; OOD blend state,
    /// recency-weighted OpponentStyleEstimate posterior, utility-ranked maneuver candidates and weighted
    /// opponent-response branches, active commitment, and FIA sporting rules state.
    /// Zero GC in Update (and when hidden); caches watched driver &amp; StringBuilder and only rebuilds text on Layout changes.
    /// Read-only visual overlay; never affects physics.
    /// </summary>
    public class TacticalDebugView : MonoBehaviour
    {
        private const float PanelWidth = 485f;
        private const float PanelHeight = 398f;
        private const float FallbackRefreshIntervalS = 0.25f;

        private F1ChaseCamera _chase;
        private F1CarController _cachedTarget;
        private AIDriver _cachedDriver;
        private AIDriver _fallbackDriver;

        private Texture2D _bg;
        private GUIStyle _title, _mono;
        private readonly StringBuilder _sb = new StringBuilder(1024);
        private readonly List<CandidateForecast> _sortedCandidates = new List<CandidateForecast>(8);

        private AIDriver _lastRenderedDriver;
        private bool _lastHadPlan;
        private float _lastPlanTimestampS = float.NaN;
        private float _nextFallbackRefreshTime;
        private string _cachedText = string.Empty;

        public static TacticalDebugView Create()
        {
            var go = new GameObject("AI_TacticalDebugView");
            var view = go.AddComponent<TacticalDebugView>();
            view.BindPrimaryChaseCamera();
            return view;
        }

        private void BindPrimaryChaseCamera()
        {
            foreach (F1ChaseCamera c in FindObjectsByType<F1ChaseCamera>())
            {
                if (!c.isSecondaryCamera)
                {
                    _chase = c;
                    break;
                }
            }
        }

        private void OnDestroy()
        {
            if (_bg != null)
            {
                Destroy(_bg);
                _bg = null;
            }
        }

        private void Update()
        {
            if (GameInput.Down(KeyCode.T))
            {
                RaceSettings.ShowTacticalDebug = !RaceSettings.ShowTacticalDebug;
                _lastPlanTimestampS = float.NaN; // force immediate refresh when toggled on
            }
        }

        private void InitStyles()
        {
            if (_title != null) return;
            _bg = new Texture2D(1, 1);
            _bg.SetPixel(0, 0, new Color(0.03f, 0.05f, 0.09f, 0.88f));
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
            Rect r = new Rect(Screen.width - PanelWidth - 14f, 14f, PanelWidth, PanelHeight);
            GUI.DrawTexture(r, _bg);

            Event ev = Event.current;
            if (ev != null && ev.type == EventType.Layout)
            {
                ManeuverPlan plan = driver.LastTacticalPlan;
                bool hasPlan = plan != null;
                bool planChanged = driver != _lastRenderedDriver
                                || hasPlan != _lastHadPlan
                                || (hasPlan && plan.Snapshot.TimestampS != _lastPlanTimestampS)
                                || (!hasPlan && Time.unscaledTime >= _nextFallbackRefreshTime);
                if (planChanged)
                {
                    _lastRenderedDriver = driver;
                    _lastHadPlan = hasPlan;
                    _lastPlanTimestampS = hasPlan ? plan.Snapshot.TimestampS : float.NaN;
                    _nextFallbackRefreshTime = Time.unscaledTime + FallbackRefreshIntervalS;
                    BuildOverlayText(driver, plan);
                }
            }

            GUI.Label(new Rect(r.x + 10f, r.y + 8f, PanelWidth - 20f, 22f), "D04 TACTICAL WORLD MODEL DEBUG", _title);
            GUI.Label(new Rect(r.x + 10f, r.y + 32f, PanelWidth - 20f, PanelHeight - 40f), _cachedText, _mono);
        }

        private void BuildOverlayText(AIDriver driver, ManeuverPlan plan)
        {
            _sb.Clear();
            OpponentIdentity id = driver.Identity;
            _sb.Append('#').Append(id.driverNumber).Append(' ').Append(id.driverName)
               .Append(" (").Append(id.shortCode).Append(" · ").Append(id.teamName).Append(")  Mode: ").Append(driver.TacticalMode).AppendLine();
            _sb.Append("Traits: agg=").Append(id.aggression.ToString("F2"))
               .Append(" late=").Append(id.lateBraking.ToString("F2"))
               .Append(" def=").Append(id.defending.ToString("F2"))
               .Append(" pat=").Append(id.patience.ToString("F2"))
               .AppendLine("  (T: hide)");

            if (plan == null)
            {
                _sb.Append("FIA: BlueFlag=").Append(driver.BlueFlag ? "ON" : "off")
                   .AppendLine("  | No action-conditioned duel snapshot yet (scripted/calm/clear road).");
                _cachedText = _sb.ToString();
                return;
            }

            DuelSnapshot s = plan.Snapshot;
            OpponentStyleEstimate st = plan.Style;
            TacticalResponseEnsembleModel ens = ModelRegistry.TacticalResponseEnsemble;
            ModelManifest manifest = ens != null ? ens.Manifest : null;
            float maxJs = manifest != null && manifest.max_epistemic_js > 0f ? manifest.max_epistemic_js : NeuralTacticalResponseModel.DefaultMaxEpistemicJs;
            float lowJs = manifest != null && manifest.epistemic_js_blend_low > 0f && manifest.epistemic_js_blend_low < maxJs
                ? manifest.epistemic_js_blend_low
                : maxJs * NeuralTacticalResponseModel.DefaultBlendLowFraction;
            float blendAlpha = plan.UsedNeuralModel
                ? NeuralTacticalResponseModel.ComputeOodBlendAlpha(plan.EpistemicJs, lowJs, maxJs)
                : (plan.UsedFallback ? 1f : 0f);

            string modelTag = plan.UsedFallback ? "FALLBACK"
                            : plan.UsedNeuralModel ? (blendAlpha > 1e-4f ? "NEURAL+TEMPLATE BLEND" : "NEURAL ENSEMBLE")
                            : "TEMPLATE";

            _sb.Append("Decision: ").Append(plan.Maneuver)
               .Append("  side=").Append(plan.TargetSide.ToString("+0;-0;0"))
               .Append("  late=").Append(plan.LateBraking ? "Y" : "N")
               .Append("  [").Append(modelTag).AppendLine("]");

            if (plan.UsedNeuralModel || (driver.TacticalMode == TacticalVariant.ActionConditionedNeural && ens != null))
            {
                int members = ens != null ? ens.MemberCount : 0;
                string ver = manifest != null && !string.IsNullOrEmpty(manifest.model_version) ? manifest.model_version : "-";
                _sb.Append("Epistemic: JS=").Append(plan.EpistemicJs.ToString("F4"))
                   .Append('/').Append(maxJs.ToString("F3"))
                   .Append("  OOD-blend=").Append(blendAlpha.ToString("P0"))
                   .Append("  (").Append(members).Append("x v").Append(ver).AppendLine(")");
            }

            _sb.Append("Duel: opp=").Append(string.IsNullOrEmpty(s.OpponentId) ? "-" : s.OpponentId)
               .Append(s.OpponentIsAhead ? " (AHEAD)" : " (BEHIND)")
               .Append(" gap=").Append(s.GapM.ToString("+0.0;-0.0"))
               .Append("m dv=").Append(s.ClosingSpeedMs.ToString("+0.0;-0.0"))
               .Append("m/s traffic=").Append(s.NearbyTrafficCount).AppendLine();

            _sb.Append("Corner: side=").Append(s.CornerSide.ToString("+0;-0;0"))
               .Append(" brakeIn=").Append(s.BrakeInM.ToString("F0"))
               .Append("m  curv=").Append(s.Curvature.ToString("F4"))
               .Append("  v=").Append((s.SelfSpeedMs * 3.6f).ToString("F0")).AppendLine("km/h");

            // FIA sporting rules state (ISC Appendix L Ch. IV: 1-move defense, no moving under braking, overlap room)
            _sb.Append("FIA: BrakeZone=").Append(s.InBrakingZone ? "LOCKED" : "open")
               .Append(" | DefMoves=").Append(s.DefensiveMovesOnStraight).Append("/1")
               .Append(" | Overlap=").Append(s.HasOverlap ? "YES" : "no");
            if (s.SBend) _sb.Append(" | S-BEND");
            if (s.InCorner) _sb.Append(" | CORNER");
            if (s.Calm) _sb.Append(" | CALM");
            if (s.MultiCarTraffic) _sb.Append(" | PACK");
            if (driver.BlueFlag) _sb.Append(" | BLUE-FLAG");
            _sb.AppendLine();

            float effSupport = driver.StyleEstimator != null && !string.IsNullOrEmpty(s.OpponentId)
                ? driver.StyleEstimator.GetEffectiveSupport(s.OpponentId, s.OpponentIsAhead)
                : st.SupportCount;
            _sb.Append("Style (n=").Append(st.SupportCount)
               .Append(", eff=").Append(effSupport.ToString("F1"))
               .Append(", unc=").Append(st.Uncertainty.ToString("F2"))
               .Append(st.IsNeutralPrior ? ", prior): " : "): ")
               .Append("H=").Append(st.PHoldLine.ToString("P0"))
               .Append(" D=").Append(st.PDefendInside.ToString("P0"))
               .Append(" L=").Append(st.PLateBrake.ToString("P0"))
               .Append(" S=").Append(st.PSwitchback.ToString("P0"))
               .Append(" Y=").Append(st.PYieldBackOut.ToString("P0")).AppendLine();

            // Zero-GC insertion sort of candidates: feasible ranked by UtilityScore descending, rejected last.
            _sortedCandidates.Clear();
            int candCount = plan.Candidates.Count;
            for (int i = 0; i < candCount; i++)
            {
                CandidateForecast cf = plan.Candidates[i];
                int pos = _sortedCandidates.Count;
                while (pos > 0 && CandidateRanksHigher(cf, _sortedCandidates[pos - 1]))
                    pos--;
                _sortedCandidates.Insert(pos, cf);
            }

            _sb.AppendLine("Candidates (ranked by utility):");
            int feasibleShown = 0;
            for (int i = 0; i < _sortedCandidates.Count; i++)
            {
                CandidateForecast cf = _sortedCandidates[i];
                if (!cf.Feasible)
                {
                    _sb.Append("  x ").Append(cf.Candidate.Maneuver)
                       .Append('(').Append(cf.Candidate.TargetSide.ToString("+0;-0;0"))
                       .Append(") REJ: ").AppendLine(cf.RejectReason ?? "infeasible");
                    continue;
                }

                bool isWinner = cf.Candidate.Maneuver == plan.Maneuver
                             && Mathf.Approximately(cf.Candidate.TargetSide, plan.TargetSide);
                _sb.Append(isWinner ? " * " : " - ")
                   .Append(cf.Candidate.Maneuver)
                   .Append('(').Append(cf.Candidate.TargetSide.ToString("+0;-0;0"))
                   .Append(") U=").Append(cf.UtilityScore.ToString("+0.00;-0.00"))
                   .Append(" m=").Append(cf.ExpectedMarginS.ToString("+0.00;-0.00"))
                   .Append("s r=").Append(cf.ExpectedRisk.ToString("F2"))
                   .Append(" clr=").Append(cf.MinClearanceAcrossBranchesM.ToString("F1"))
                   .Append("m H=").Append(cf.ResponseEntropy.ToString("F2"));
                if (cf.UsedNeuralResponse)
                    _sb.Append(" JS=").Append(cf.EpistemicJs.ToString("F3"));
                _sb.AppendLine();

                if (feasibleShown < 2 && cf.Branches.Count > 0)
                {
                    _sb.Append("      branches: ");
                    for (int b = 0; b < cf.Branches.Count; b++)
                    {
                        ResponseBranchForecast br = cf.Branches[b];
                        if (br.Weight < 0.08f) continue;
                        _sb.Append(ShortResp(br.Response))
                           .Append('(').Append(br.Weight.ToString("P0"))
                           .Append(':').Append(br.ExitMarginS.ToString("+0.00;-0.00")).Append("s) ");
                    }
                    _sb.AppendLine();
                }
                feasibleShown++;
            }

            if (!string.IsNullOrEmpty(plan.AbortReason))
                _sb.Append("Abort: ").AppendLine(plan.AbortReason);

            _cachedText = _sb.ToString();
        }

        private static bool CandidateRanksHigher(CandidateForecast a, CandidateForecast b)
        {
            if (a.Feasible != b.Feasible) return a.Feasible;
            if (!a.Feasible) return false;
            return a.UtilityScore > b.UtilityScore;
        }

        private AIDriver WatchedDriver()
        {
            if (_chase == null) BindPrimaryChaseCamera();

            F1CarController target = _chase != null ? _chase.ActiveTarget : null;
            if (target != _cachedTarget)
            {
                _cachedTarget = target;
                _cachedDriver = target != null ? target.GetComponent<AIDriver>() : null;
            }
            if (_cachedDriver != null) return _cachedDriver;

            if (_fallbackDriver == null)
                _fallbackDriver = FindAnyObjectByType<AIDriver>();
            return _fallbackDriver;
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
