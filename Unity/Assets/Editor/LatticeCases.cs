using System;
using F1Racing.AI.Driving;
using UnityEngine;

/// <summary>v1.2 D04 lattice duel cases (pure, no scene). Also run by the scratchpad harness.</summary>
internal static class LatticeCases
{
    static readonly float[] Offsets = { -6f, -4f, -2f, 0f, 2f, 4f, 6f };

    static Func<float, float>[] Each(Func<int, float> value)
    {
        var a = new Func<float, float>[Offsets.Length];
        for (int j = 0; j < a.Length; j++) { float x = value(j); a[j] = d => x; }
        return a;
    }

    /// <summary>A straight: every lane plans 70 m/s, same length; 5 m/s^2 acceleration, +20 per unit of drag removed (tow, DRS).</summary>
    public static LatticeContext Straight(float speed, params LatticeCar[] cars) => new LatticeContext
    {
        Now = 10f, SpeedMs = speed, SplineM = 100f, LoopM = 5000f, OffsetM = 0f, BrakeDecelMs2 = 28f,
        LaneOffsetsM = Offsets, LanePlans = Each(j => 70f), LaneStretch = Each(j => 1f),
        AccelAt = (v, drag) => 5f + 20f * (1f - drag), Accel = v => 5f, DrsScale = 1f, SlipstreamCut = 0.25f, HeadwayS = 0.15f,
        Cars = cars, CarCount = cars.Length,
    };

    public static LatticeCar Car(float gap, float lat, float speed) => new LatticeCar { GapM = gap, LateralM = lat, SpeedMs = speed, Plan = d => speed };

    public static void Run(Action<bool, string> check)
    {
        var id = new OpponentIdentity("duel", 0f, 0.5f, Color.white, 0.5f, 1f, 0f); // patience 0, defending 1
        LatticeTacticalDriver New() => new LatticeTacticalDriver(id, 2f);

        LatticeDecision d = New().Decide(Straight(65f, Car(20f, 0f, 50f)));
        check(d.Started && Mathf.Abs(d.OffsetM) >= 2f, $"lattice: slower car ahead on the line, free lanes: move out to pass ({d.Reason})");

        d = New().Decide(Straight(65f, Car(20f, 0f, 50f), Car(0f, -3f, 65f), Car(0f, 3f, 65f)));
        check(!d.Started && d.OffsetM == 0f, $"lattice: cars alongside on both sides: stay and follow ({d.Reason})");

        d = New().Decide(Straight(65f, Car(30f, 0f, 65f)));
        check(!d.Started && d.OffsetM == 0f, $"lattice: same-speed car far ahead: keep the line ({d.Reason})");

        d = New().Decide(Straight(65f, Car(20f, 0f, 50f), Car(0f, -3f, 65f)));
        check(d.OffsetM > 0f, $"lattice: car alongside on the left: pass on the right ({d.Reason})");

        LatticeContext tiny = Straight(65f, Car(7.5f, 0f, 64.7f));
        tiny.LanePlans = Each(j => 65f);
        d = New().Decide(tiny);
        check(!d.Started, $"lattice: a tiny gain does not beat the switch cost ({d.Reason})");

        LatticeContext calm = Straight(65f, Car(20f, 0f, 50f));
        calm.Calm = true;
        d = New().Decide(calm);
        check(Mathf.Abs(d.Lane - 3) <= 1, $"lattice: lap-1 calm: at most one lane step ({d.Reason})");
        LatticeContext corner = calm;
        corner.Calm = false;
        corner.InCorner = true;
        d = New().Decide(corner);
        check(Mathf.Abs(d.Lane - 3) <= 1, $"lattice: mid-corner: at most one lane step ({d.Reason})");

        // No weaving: moved left to pass, then 1.5 s later the right looks better; it may not swing back yet.
        var weaver = New();
        LatticeContext first = Straight(65f, Car(20f, 0f, 50f), Car(0f, 3f, 65f)); // right blocked: goes left
        d = weaver.Decide(first);
        LatticeContext later = Straight(65f, Car(20f, -4f, 50f));                 // slow car now on the left
        later.Now = 11.5f; later.OffsetM = d.OffsetM;
        LatticeDecision back = weaver.Decide(later);
        check(d.OffsetM < 0f && !back.Started, $"lattice: no swing back to the other side within {LatticeTacticalDriver.ReverseHoldS} s ({back.Reason})");
        later.Now = 14f;
        check(weaver.Decide(later).Started, "lattice: after the hold it may move back");

        // Slipstream pass (tow races): 35 m behind a same-speed car (the 1.2 s / 2.6 m tow band keeps the tow while moving out,
        // so from 25 m a pull-out pays) on a long straight, stay in the tow and close up; once held
        // at the safety filter's gap with DRS (speed in hand), pull out.
        LatticeContext Towing(float gap, float drs)
        {
            LatticeContext c = Straight(70f, Car(gap, 0f, 70f));
            c.LanePlans = Each(j => 90f);
            c.Cars[0].Plan = x => 90f;
            c.DrsScale = drs;
            return c;
        }
        d = New().Decide(Towing(35f, 1f));
        check(!d.Started && d.OffsetM == 0f, $"lattice: far back in the tow: stay in it, no early pull-out ({d.Reason})");
        d = New().Decide(Towing(16f, 0.9f));
        check(d.Started && Mathf.Abs(d.OffsetM) >= 4f, $"lattice: held at the filter's gap with DRS: pull out to pass ({d.Reason})");

        // Late braking on the inside of the next (right-hand) corner, only with a way to back out.
        LatticeContext dive = Straight(65f, Car(20f, 0f, 50f));
        dive.CornerSide = 1f; dive.BrakeInM = 80f; dive.CornerExitM = 400f;
        dive.LaneStretch = Each(j => j > 3 ? 0.99f : 1f); // the inside is shorter
        d = New().Decide(dive);
        check(d.OffsetM > 0f && d.Late, $"lattice: inside of the next corner, can back out: brake later ({d.Reason})");
        LatticeContext noAbort = dive;
        noAbort.SpeedMs = 80f;
        noAbort.Cars = new[] { Car(30f, 0f, 40f) };
        d = New().Decide(noAbort);
        check(!d.Late, $"lattice: no way to back out: no late braking ({d.Reason})");

        // Defence: a faster car 10 m behind before a right-hander. The outside lanes are slow; moving half over covers both
        // the line and the inside, so its best reply gets nowhere.
        LatticeContext Chased()
        {
            LatticeContext c = Straight(60f, Car(-10f, 0f, 75f));
            c.Cars[0].Plan = x => 80f;
            c.AccelAt = (v, drag) => 0f; // at its limit; the car behind has speed in hand
            c.HeadwayS = 0f; // defence logic alone: with the filter's gap the attacker is held 16 m back and is no threat in 3 s
            c.LanePlans = Each(j => j < 3 ? 60f : 80f);
            c.CornerSide = 1f; c.BrakeInM = 100f; c.CornerExitM = 400f;
            return c;
        }
        var defender = New();
        d = defender.Decide(Chased());
        check(d.Started && d.Defending && d.OffsetM > 0f, $"lattice: a threatened car covers the inside ({d.Reason})");
        LatticeContext held = Chased();
        held.Now = 10.5f; held.OffsetM = 1f;
        check(defender.Decide(held).Defending, "lattice: the defence is held to the corner exit");
        LatticeContext past = Chased();
        past.Now = 13f; past.SplineM = 420f; past.OffsetM = d.OffsetM;
        defender.Decide(past);
        LatticeContext again = Chased();
        again.Now = 15f; again.SplineM = 130f; again.OffsetM = 0f;
        defender.Release(); // back on the line, same corner ahead
        check(!defender.Decide(again).Defending, "lattice: one defensive move per corner");
        LatticeContext braking = Chased();
        braking.BrakeInM = 10f;
        check(!New().Decide(braking).Defending, "lattice: no defensive move in the braking zone");
    }
}
