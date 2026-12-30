using System.Text.Json;
using System.Text.Json.Nodes;
using TswMp.Api;
using TswMp.Protocol;
using TswMp.Server;

internal static partial class ShadowTests
{
    private static Guid Id(string id) => GuidWire.ParseHex32(id);
    private static readonly Guid SlipA = Id("7E9405204BB14758289C919118018442");
    private static readonly Guid SlipB = Id("8C4A92A847A2DE28B1809BA3B09EE0C3");
    private static readonly Guid StraightA = Id("9BC2B6F44C5EEF65B0606A8CB6B298D4");
    private static readonly Guid StraightB = Id("9239FC674DC1AEBC76532F834115406E");
    private static Dictionary<(string Node, Guid InRibbon), Guid> StraightPreview() =>
        Stations.PreviewDoubleSlips(States, new Dictionary<Guid, Guid> { [SlipA] = StraightA, [SlipB] = StraightB });

    private static void RunDoubleSlips(Action<string, Action> run, Action<bool, string?> check)
    {
        run("Double slips: 58 double slips, 11 single slips and 10 crossings route by EDoubleSlipState", () =>
        {
            check(Stations.DoubleSlips.Count() == 58 && Stations.SingleSlips.Count() == 11 &&
                Stations.Crossings.Count() == 10 && Stations.CoversTurnouts(States), "all Osten complex junctions loaded");

            foreach (var slip in Stations.DoubleSlips)
            {
                check(slip.Paths.Count == 4, "four possible passages");
                for (byte state = 0; state < 4; state++)
                {
                    var p = slip.Paths[state];
                    var custom = new Dictionary<Guid, byte>(States) { [slip.Id] = state };
                    var route = Stations.RouteFor(custom);
                    var inside = Stations.RailNodes(p.First);
                    var input = Stations.RailNodes(p.Ingoing);
                    byte dir = (byte)(input.NodeB == inside.NodeA || input.NodeB == inside.NodeB ? 0 : 1);
                    var origin = new RailPosition(p.Ingoing, .5, dir);
                    double span = Stations.RailLength(p.Ingoing) / 2 + Stations.RailLength(p.First) +
                        (p.Second is { } half ? Stations.RailLength(half) : 0) + Stations.RailLength(p.Outgoing) / 2;
                    var end = Stations.Advance(origin, span, route);
                    check(end is { } pt && pt.Ribbon == p.Outgoing && Math.Abs(pt.Fraction - .5) < 1e-8,
                        $"wrong exit {slip.Id} state={state} {p}");
                    var back = Stations.Advance(end!.Value, -span, route);
                    check(back is { } b && b.Ribbon == p.Ingoing && Math.Abs(b.Fraction - .5) < 1e-8 &&
                        b.Direction == dir, "reverse traversal");
                    check(Stations.SwitchesAlong(origin, span, route)!.SetEquals([slip.Id]), "count junction once");
                    check(Sections.SectionsUnderTrain(Stations, end.Value, span, route)!.Contains(slip.Section),
                        "common section occupied");
                    foreach (var r in p.Second is { } s ? new[] { p.First, s } : new[] { p.First })
                        check(Sections.SectionsAt(new RailPosition(r, .5, 0))!.SetEquals([slip.Section]), "section geometry");

                    // Unselected leg must fail closed (cannot enter on the other outgoing rail)
                    var alternative = slip.Paths.First(x => x.Outgoing != p.Outgoing).Outgoing;
                    check(!route.Any(pair => pair.Key.InRibbon == alternative &&
                        Stations.DoubleSlipAt(pair.Key.Node)?.Id == slip.Id), "blocked reverse entry");
                }
            }

            foreach (var sSlip in Stations.SingleSlips)
            {
                check(sSlip.Paths.Count == 3, "three single slip passages");
                for (byte state = 0; state < 3; state++)
                {
                    var p = sSlip.Paths[state];
                    var custom = new Dictionary<Guid, byte>(States) { [sSlip.Id] = state };
                    var route = Stations.RouteFor(custom);
                    var inside = Stations.RailNodes(p.First);
                    var input = Stations.RailNodes(p.Ingoing);
                    byte dir = (byte)(input.NodeB == inside.NodeA || input.NodeB == inside.NodeB ? 0 : 1);
                    var origin = new RailPosition(p.Ingoing, .5, dir);
                    double span = Stations.RailLength(p.Ingoing) / 2 + Stations.RailLength(p.First) + Stations.RailLength(p.Outgoing) / 2;
                    var end = Stations.Advance(origin, span, route);
                    check(end is { } pt && pt.Ribbon == p.Outgoing && Math.Abs(pt.Fraction - .5) < 1e-8,
                        $"single slip exit {sSlip.Id} state={state}");
                    check(Stations.SwitchesAlong(origin, span, route)!.SetEquals([sSlip.Id]), "single slip switch tracked");
                }
            }

            foreach (var cr in Stations.Crossings)
            {
                var route = Stations.RouteFor(States);
                check(route.ContainsKey((cr.CenterNode, cr.Ingoing1)), $"crossing {cr.Id} path 1 mapped");
                if (!cr.Switchable)
                    check(route.ContainsKey((cr.CenterNode, cr.Ingoing2)), $"fixed crossing {cr.Id} path 2 mapped");
            }
        });

        run("Double slips: real 86_ZU3 routes via SlipA=1/SlipB=0 and fails closed on misaligned states", () =>
        {
            var signal = Signals.Signals.Values.Single(s => s.SignalIdText == "86_ZU3");
            var start = new RailPosition(signal.Ribbon, signal.Pos, 0);

            // Confirmed states (SlipA=1 CrossingState2, SlipB=0 CrossingState1) match exact catalogue route 0 -> 84_P15
            var match = Signals.CompatibleRoutes(signal, States).Single();
            var next = Signals.NextSignal(start, PathMap, minDistance: .02)!;
            check(match.Route.Index == 0 && next.Signal.SignalIdText == "84_P15" &&
                Math.Abs(next.DistanceM - match.Route.DistanceM) < .001, "exact straight catalogue exit");
            check(Stations.SwitchesAlong(start, next.DistanceM, PathMap)!.SetEquals(match.Route.Junctions),
                "observed junctions match the catalogue");

            // Misaligned or invalid SlipA states (0, 2, 3, 4) MUST NOT authorize route 0
            foreach (byte position in new byte[] { 0, 2, 3, 4 })
            {
                var sample = new Dictionary<Guid, byte>(States) { [SlipA] = position };
                check(Stations.CoversTurnouts(sample) == (position < 4), "valid byte range");
                check(Signals.CompatibleRoutes(signal, sample).Count == 0, $"misaligned state={position} fails closed");
            }

            var partial = new Dictionary<Guid, byte>(States);
            partial.Remove(SlipA);
            check(!Stations.CoversTurnouts(partial), "missing slip in layout");
            check(Signals.CompatibleRoutes(signal, partial).Count == 0, "missing slip fails closed");

            bool Invalid(Dictionary<Guid, byte> layout, Guid via)
            {
                try { Stations.PreviewDoubleSlips(layout, new Dictionary<Guid, Guid> { [SlipA] = via }); }
                catch (ArgumentException) { return true; }
                return false;
            }
            check(Invalid(partial, StraightA) && Invalid(States, StraightB), "absent or unrelated selection");

            // Curved preview exits must fail closed against misaligned downstream turnouts
            foreach (var (via, stop, metres) in new[]
            {
                (new Dictionary<Guid, Guid> { [SlipA] = Id("9F75835E470492A8A0B30391A063EE3C") },
                    "0E2D7FD24820878FC33BF3B08AF523B6", 145.76),
                (new Dictionary<Guid, Guid> { [SlipA] = StraightA, [SlipB] = Id("0CA228B349D5D259AF7DF782B830E61F") },
                    "6E3EFE484B45690B95466F8E1A639F3F", 283.28)
            })
            {
                var curved = Stations.PreviewDoubleSlips(States, via);
                var fork = Stations.FirstUnresolvedFork(start, 1000, curved)!.Value;
                check(fork.Node == stop && Math.Abs(fork.DistanceM - metres) < .01 &&
                    Signals.CompatibleRoutes(signal, States, curved).Count == 0, "do not trail a misaligned turnout");
            }
            Console.WriteLine($"  86_ZU3 -> {next.Signal.SignalIdText} via confirmed SlipA=1/SlipB=0: {next.DistanceM:F5} m");
        });

        run("Double slips: host authorizes 86_ZU3 route 0, protects both slips and blocks conflicting traffic", () =>
        {
            var signal = Signals.Signals.Values.Single(s => s.SignalIdText == "86_ZU3");
            var origin = Stations.Advance(new(signal.Ribbon, signal.Pos, 0), -120, PathMap)!.Value;
            var s = new Scenario(formation: "br146", initial: origin);
            s.Move(0, 0, origin);
            check(s.Verdict is { Decision: "ALLOW", Signal: "86_ZU3", RouteIndex: 0 } &&
                s.Verdict.ReservedSwitches!.Contains(SlipA) && s.Verdict.ReservedSwitches!.Contains(SlipB) &&
                s.Verdict.ReservedSections!.Contains("FB96938148FA054215E62A9ADC6ECF69"),
                $"confirmed slips authorize route 0: {s.Verdict}");

            // A train standing on the conflicting side leg of SlipA shares the section and forces HOLD
            var conflicting = new RailPosition(Id("9F75835E470492A8A0B30391A063EE3C"), .5, 0);
            var preview = new AuthorityShadow();
            var a = new ShadowInput(new(17, "br146", origin.Ribbon, origin.Fraction, origin.Direction),
                20, Reference: origin);
            var b = new ShadowInput(new(18, "test", conflicting.Ribbon, .5, 0), 2, Reference: conflicting, Parked: true);
            preview.Evaluate(100, [a, b], Stations, Signals, Sections, States, States.Keys.ToDictionary(k => k, _ => 0u), PathMap);
            check(preview.Latest!.Trains.Single(x => x.Net == 17) is { Decision: "HOLD", Reason: "block occupied" },
                "side path shares the section");
        });

        run("Double slips: legacy station index stays readable, malformed topology rejected", () =>
        {
            var root = JsonNode.Parse(File.ReadAllText(Data("stations.json")))!.AsObject();
            var rows = root["double_slips"]!;
            root.Remove("double_slips");
            root.Remove("single_slips");
            root.Remove("crossings");
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, root.ToJsonString());
                var legacy = StationIndex.Load(file);
                check(!legacy.DoubleSlips.Any() && legacy.RouteFor(States).Count < PathMap.Count, "old format readable");
                root["double_slips"] = rows;
                rows[GuidWire.ToHexUpper(SlipA)]!["Crossing1"] = GuidWire.ToHexUpper(StraightB);
                File.WriteAllText(file, root.ToJsonString());
                try { StationIndex.Load(file); }
                catch (FormatException) { return; }
                check(false, "mismatched ribbons accepted");
            }
            finally { File.Delete(file); }
        });
    }
}
