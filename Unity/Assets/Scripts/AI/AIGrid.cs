using System;
using System.Collections.Generic;
using F1Racing.AI.Driving;
using F1Racing.AI.Integration;
using F1Racing.AI.Models;
using F1Racing.Race;
using F1Racing.Track;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.AI
{
    /// <summary>
    /// Composition root for AI opponents: turns the second car into an AI driver, clones it into the next
    /// grid slots, and gives each one a stable identity and livery. Created by GameModeManager on scene load.
    /// The difficulty is the player's manual menu choice, applied once here and locked for the race.
    /// Debug keys: F8 pings the Python AI service, F7 asks it for a (not applied) difficulty proposal.
    /// </summary>
    public class AIGrid : MonoBehaviour
    {
        public int pythonTimeoutMs = 250;

        // Official 2026 Formula 1 team livery colours (visual only).
        private static readonly Color McLarenPapaya   = new Color(1.00f, 0.50f, 0.00f); // #FF8000
        private static readonly Color RedBullNavy     = new Color(0.12f, 0.23f, 0.54f); // #1E3A8A
        private static readonly Color FerrariRed      = new Color(0.91f, 0.00f, 0.18f); // #E8002D
        private static readonly Color MercedesTeal    = new Color(0.15f, 0.96f, 0.82f); // #27F4D2
        private static readonly Color AstonGreen      = new Color(0.13f, 0.60f, 0.44f); // #229971
        private static readonly Color WilliamsBlue    = new Color(0.09f, 0.41f, 0.86f); // #1868DB
        private static readonly Color RacingBullsBlue = new Color(0.40f, 0.57f, 1.00f); // #6692FF
        private static readonly Color AlpinePink      = new Color(1.00f, 0.42f, 0.71f); // #FF6BB5
        private static readonly Color HaasWhite       = new Color(0.90f, 0.91f, 0.93f); // #E6E8EC
        private static readonly Color AudiTitanium    = new Color(0.60f, 0.64f, 0.68f); // #98A2AD (with Audi Red accent)
        private static readonly Color CadillacBlack   = new Color(0.17f, 0.19f, 0.23f); // #2B303A (with White accent)

        // Official 2026 F1 22-driver, 11-team grid: name, skill offset (delta_i), aggression, team livery,
        // v1.2 driving style (lateBraking, defending, patience), FIA 3-letter code, car number, team, helmet accent.
        // Shared physics for every car; skillOffset & style only shape pace targets and tactical risk/branch weights.
        public static readonly OpponentIdentity[] Roster =
        {
            // Front-runners: Red Bull, McLaren, Ferrari, Mercedes
            new OpponentIdentity("Max Verstappen",    0.080f, 0.92f, RedBullNavy,     0.95f, 0.92f, 0.35f, "VER",  3, "Red Bull Racing", new Color(1.00f, 0.32f, 0.00f)),
            new OpponentIdentity("Lando Norris",      0.075f, 0.68f, McLarenPapaya,   0.74f, 0.68f, 0.68f, "NOR",  1, "McLaren",         new Color(0.83f, 1.00f, 0.00f)),
            new OpponentIdentity("Charles Leclerc",   0.070f, 0.80f, FerrariRed,      0.90f, 0.76f, 0.48f, "LEC", 16, "Ferrari",         new Color(1.00f, 1.00f, 1.00f)),
            new OpponentIdentity("Oscar Piastri",     0.068f, 0.64f, McLarenPapaya,   0.74f, 0.80f, 0.82f, "PIA", 81, "McLaren",         new Color(0.00f, 0.76f, 1.00f)),
            new OpponentIdentity("George Russell",    0.064f, 0.72f, MercedesTeal,    0.76f, 0.80f, 0.62f, "RUS", 63, "Mercedes",        new Color(0.08f, 0.40f, 1.00f)),
            new OpponentIdentity("Lewis Hamilton",    0.062f, 0.66f, FerrariRed,      0.86f, 0.82f, 0.80f, "HAM", 44, "Ferrari",         new Color(1.00f, 0.90f, 0.00f)),
            new OpponentIdentity("Kimi Antonelli",    0.042f, 0.76f, MercedesTeal,    0.78f, 0.58f, 0.45f, "ANT", 12, "Mercedes",        new Color(0.00f, 0.71f, 1.00f)),
            new OpponentIdentity("Isack Hadjar",      0.036f, 0.82f, RedBullNavy,     0.80f, 0.62f, 0.38f, "HAD",  6, "Red Bull Racing", new Color(1.00f, 0.84f, 0.00f)),

            // Upper midfield: Aston Martin, Williams, Alpine
            new OpponentIdentity("Fernando Alonso",   0.048f, 0.82f, AstonGreen,      0.82f, 0.95f, 0.78f, "ALO", 14, "Aston Martin",    new Color(0.00f, 0.66f, 0.91f)),
            new OpponentIdentity("Carlos Sainz",      0.044f, 0.62f, WilliamsBlue,    0.72f, 0.82f, 0.80f, "SAI", 55, "Williams",        new Color(0.90f, 0.12f, 0.16f)),
            new OpponentIdentity("Alexander Albon",   0.030f, 0.55f, WilliamsBlue,    0.66f, 0.76f, 0.78f, "ALB", 23, "Williams",        new Color(0.43f, 0.76f, 0.89f)),
            new OpponentIdentity("Pierre Gasly",      0.022f, 0.68f, AlpinePink,      0.72f, 0.68f, 0.60f, "GAS", 10, "Alpine",          new Color(0.00f, 0.58f, 0.80f)),

            // Midfield & works projects: Audi, Racing Bulls, Haas, Aston Martin
            new OpponentIdentity("Nico Hülkenberg",   0.018f, 0.58f, AudiTitanium,    0.68f, 0.78f, 0.76f, "HUL", 27, "Audi",            new Color(0.96f, 0.02f, 0.22f)),
            new OpponentIdentity("Liam Lawson",       0.014f, 0.82f, RacingBullsBlue, 0.76f, 0.74f, 0.40f, "LAW", 30, "Racing Bulls",    new Color(1.00f, 0.23f, 0.19f)),
            new OpponentIdentity("Esteban Ocon",      0.012f, 0.74f, HaasWhite,       0.68f, 0.88f, 0.52f, "OCO", 31, "Haas",            new Color(0.90f, 0.00f, 0.17f)),
            new OpponentIdentity("Oliver Bearman",    0.008f, 0.72f, HaasWhite,       0.76f, 0.58f, 0.54f, "BEA", 87, "Haas",            new Color(0.11f, 0.43f, 0.95f)),
            new OpponentIdentity("Lance Stroll",      0.002f, 0.64f, AstonGreen,      0.60f, 0.68f, 0.48f, "STR", 18, "Aston Martin",    new Color(0.85f, 1.00f, 0.00f)),
            new OpponentIdentity("Gabriel Bortoleto", -0.004f, 0.70f, AudiTitanium,   0.74f, 0.62f, 0.58f, "BOR",  5, "Audi",            new Color(0.00f, 0.78f, 0.33f)),
            new OpponentIdentity("Franco Colapinto",  -0.008f, 0.78f, AlpinePink,     0.80f, 0.54f, 0.36f, "COL", 43, "Alpine",          new Color(0.40f, 0.78f, 1.00f)),

            // New 11th team (Cadillac) & rookie charge
            new OpponentIdentity("Sergio Pérez",      -0.010f, 0.58f, CadillacBlack,  0.66f, 0.90f, 0.74f, "PER", 11, "Cadillac",        new Color(1.00f, 0.80f, 0.00f)),
            new OpponentIdentity("Valtteri Bottas",   -0.014f, 0.44f, CadillacBlack,  0.58f, 0.64f, 0.82f, "BOT", 77, "Cadillac",        new Color(0.00f, 0.69f, 1.00f)),
            new OpponentIdentity("Arvid Lindblad",    -0.016f, 0.78f, RacingBullsBlue,0.76f, 0.52f, 0.38f, "LIN", 41, "Racing Bulls",    new Color(1.00f, 1.00f, 1.00f)),
        };

        /// <summary>Per-grid copy (OpponentIdentity is a struct), so one grid can't change the shared roster.</summary>
        public OpponentIdentity[] identities = (OpponentIdentity[])Roster.Clone();

        private const int RecentLapCount = 20;
        private readonly List<AIDriver> _drivers = new List<AIDriver>(22);
        private readonly Queue<LapObservation> _recentLaps = new Queue<LapObservation>(RecentLapCount);

        public IReadOnlyList<AIDriver> Drivers => _drivers;

        public static AIGrid Create(F1TrackGenerator track, F1CarController player, F1CarController template,
                                    int opponents, float difficulty, bool sweep)
        {
            var grid = new GameObject("AIGrid").AddComponent<AIGrid>();
            grid.Setup(track, player, template, opponents, difficulty, sweep);
            return grid;
        }

        private void Setup(F1TrackGenerator track, F1CarController player, F1CarController template, int opponents, float difficulty, bool sweep)
        {
            int count = sweep ? 1 : Mathf.Clamp(opponents, 1, identities.Length);
            if (sweep && player != null) player.gameObject.SetActive(false); // the sweep times one car in clean air

            // Pre-warm approved neural ensembles during scene load so first live tactical duel has zero disk-I/O hitch.
            if (!sweep && RaceSettings.TacticalMode == TacticalVariant.ActionConditionedNeural)
                ModelRegistry.EnsureLoaded();

            bool hasHuman = !sweep && player != null && player.gameObject.activeSelf;
            var field = new List<TrackProgress>(count + (hasHuman ? 1 : 0));
            if (hasHuman) field.Add(player.GetComponent<TrackProgress>());

            var cars = new List<F1CarController>(count);
            for (int i = 0; i < count; i++)
            {
                F1CarController car = i == 0 ? template : Instantiate(template);
                car.name = $"AI_{identities[i].shortCode}_{identities[i].driverNumber}";
                car.carName = identities[i].driverName;
                CarLivery.Apply(car, identities[i].livery, identities[i].accentColor);
                // Put rank 1 (identities[0]) on Pole Position (slot 0) in AI-only races; slot 0 is reserved for the human when active.
                track.GetStartingGridSlot(hasHuman ? i + 1 : i, out Vector3 pos, out Quaternion rot);
                var rb = car.GetComponent<Rigidbody>();
                rb.position = pos;
                rb.rotation = rot;
                car.transform.SetPositionAndRotation(pos, rot);
                cars.Add(car);
                field.Add(car.GetComponent<TrackProgress>());
            }

            // One racing line per track, shared by every AI car (same usable width as AIDriver's lane clamp).
            RacingLine line = RacingLine.Build(track.Spline, track.trackWidth * 0.5f - AIDriver.LineEdgeMarginM); // inside the white lines (track limits)
            OpponentIdentity[] racing = PaceProfileMapper.RelativeToBest(identities, count);
            if (_drivers.Capacity < count) _drivers.Capacity = count;
            for (int i = 0; i < count; i++)
            {
                var driver = cars[i].gameObject.AddComponent<AIDriver>();
                driver.Init(racing[i], track, field, difficulty, line);
                driver.LapObserved += Remember;
                _drivers.Add(driver);
            }

            if (sweep) gameObject.AddComponent<PaceSweep>().Begin(_drivers[0]);
            else
            {
                float[] learned = TrackLearning.Load(TrackLearning.Key(track.Spline.TotalLength, F1TrackGenerator.StartLineDistance, template.PhysicsSpecKey()));
                int capped = 0;
                if (learned != null)
                {
                    for (int i = 0; i < learned.Length; i++)
                        if (learned[i] < 1f) capped++;
                }
                for (int i = 0; i < _drivers.Count; i++) _drivers[i].PreloadScale(learned);
                Debug.Log($"[Race] track learning: loaded {capped} capped line points from {TrackLearning.FilePath}");
            }
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _drivers.Count; i++)
                if (_drivers[i] != null) _drivers[i].LapObserved -= Remember;
        }

        private void Remember(LapObservation lap)
        {
            _recentLaps.Enqueue(lap);
            while (_recentLaps.Count > RecentLapCount) _recentLaps.Dequeue();
        }

        private void Update()
        {
            // Strictly zero GC when debug probe keys are not pressed.
            if (GameInput.Down(KeyCode.F8)) Probe(new PythonAIClient.Request { type = "ping" });
            if (GameInput.Down(KeyCode.F7) && _drivers.Count > 0)
                Probe(new PythonAIClient.Request
                {
                    type = "recommend_difficulty",
                    current = _drivers[0].Difficulty,
                    laps = _recentLaps.ToArray(),
                });
        }

        private async void Probe(PythonAIClient.Request request)
        {
            try
            {
                PythonAIClient.Reply reply = await PythonAIClient.Send(request, pythonTimeoutMs);
                // Logged only: nothing is applied until the FairnessGovernor and DifficultyConfigApplier exist.
                Debug.Log(reply == null
                    ? $"[AI bridge] {request.type}: no valid reply (service down, timeout or invalid), keeping current setting"
                    : $"[AI bridge] {request.type}: {JsonUtility.ToJson(reply)}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AI bridge] {request.type}: probe exception: {ex.Message}");
            }
        }
    }
}
