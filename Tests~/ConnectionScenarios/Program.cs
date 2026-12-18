// The shared connection scenarios (couch-netcode-fixtures connection/scenarios.json),
// run against CouchLobbySession and a real CouchConnection. Run it from the
// package root, where the default --scenarios path is. The Godot SDK
// (netcode/fixtures/run_connection_scenarios.gd) and the web SDK
// (packages/couch-sdk/test/connection-scenarios.test.ts) run the same file, so
// behaviour that changes in one SDK fails here until the file, and then every
// SDK, changes.
//
//   dotnet run --project "Tests~/ConnectionScenarios" -- [--scenarios=<file>] [--observe=<file>] [--only=<id>]
//
// One player runs the driver over a scripted lobby; the others are scripted. A
// step is one action, then what the game and the wire saw since the step
// before: `expect` lists all of it, in order, each entry led by its channel;
// `is` is the connection's state after it. An unknown action or option fails.
// --observe writes what was seen in place of checking it, to draft a scenario.
//
// Exit codes: 0 = every scenario passed, 1 = one failed, 2 = not loaded.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Animo.CouchGames.Net;

internal static class Program
{
    private const string Schema = "couch.connection.scenarios/v1";
    private static readonly string[] Actions = { "start", "stop", "fail", "roster", "wait", "frame", "snapshot", "intent", "state" };
    private static readonly string[] Options = { "web", "routed", "maxInputPlayers", "dropIn", "provider", "onEnded", "seqs" };
    private const int PollMs = 250;

    private static int Main(string[] argv)
    {
        var args = argv.Where(a => a.StartsWith("--") && a.Contains('=')).ToDictionary(a => a.Substring(0, a.IndexOf('=')), a => a.Substring(a.IndexOf('=') + 1));
        var path = args.TryGetValue("--scenarios", out var p) ? p : "scripts/connection-scenarios.json";
        Dictionary<string, object> doc;
        try
        {
            doc = (Dictionary<string, object>)CouchJson.Parse(File.ReadAllText(path));
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"COUCH_CONNECTION_SCENARIOS: no scenarios in '{path}': {err.Message}");
            return 2;
        }
        if ((doc.TryGetValue("schema", out var schema) ? schema as string : null) != Schema || !(doc["scenarios"] is List<object> scenarios) || scenarios.Count == 0)
        {
            Console.Error.WriteLine($"COUCH_CONNECTION_SCENARIOS: no scenarios of {Schema} in '{path}'");
            return 2;
        }
        args.TryGetValue("--only", out var only);
        var observe = args.TryGetValue("--observe", out var observePath);
        var observed = new Dictionary<string, object>();
        var failed = 0;
        var total = 0;
        foreach (Dictionary<string, object> scenario in scenarios)
        {
            var id = (string)scenario["id"];
            if (only != null && only != id) continue;
            total++;
            var run = new Run(scenario);
            List<string> problems;
            try
            {
                problems = run.Play();
            }
            catch (Exception err)
            {
                problems = new List<string> { $"threw: {err}" };
            }
            observed[id] = run.Observed;
            if (problems.Count == 0 || observe)
            {
                Console.WriteLine($"  PASS: {id}");
                continue;
            }
            failed++;
            var rules = string.Join(", ", ((List<object>)scenario["rules"]).Cast<string>());
            Console.Error.WriteLine($"  FAIL: {id} (rules {rules}): {scenario["title"]}");
            foreach (var problem in problems) Console.Error.WriteLine("    " + problem);
        }
        if (observe)
        {
            File.WriteAllText(observePath, CouchJson.Stringify(observed));
            Console.WriteLine($"COUCH_CONNECTION_SCENARIOS_OBSERVED: {total} scenario(s), checked against nothing");
            return 0;
        }
        if (failed > 0)
        {
            Console.Error.WriteLine($"COUCH_CONNECTION_SCENARIOS_FAILED: {failed} of {total} scenario(s)");
            return 1;
        }
        Console.WriteLine($"COUCH_CONNECTION_SCENARIOS_OK: {total} scenario(s)");
        return 0;
    }

    private sealed class Run
    {
        private readonly Dictionary<string, object> scenario;
        private readonly List<string> seen = new List<string>();
        public readonly List<object> Observed = new List<object>();
        private long now = 1000;
        private long epoch;

        public Run(Dictionary<string, object> scenario)
        {
            this.scenario = scenario;
        }

        private void See(string channel, string entry) => seen.Add($"{channel} {entry}");

        public List<string> Play()
        {
            var problems = new List<string>();
            var options = (Dictionary<string, object>)scenario["options"];
            foreach (var key in options.Keys) if (!Options.Contains(key)) problems.Add($"unknown option {key}");
            bool Flag(string key) => options.TryGetValue(key, out var v) && v is bool b && b;

            CouchLobbySession driver = null;
            var lobby = new ScriptedLobby((string)scenario["me"], Rows((List<object>)scenario["roster"]), (data, target) =>
            {
                var envelope = CouchEnvelope.FromJsonFrame(data, out _);
                if (driver.IsHost) epoch = envelope.Epoch;
                var to = target?.UserId ?? (target?.Role == "host" ? "host" : "all");
                var body = envelope.Body;
                var what = "";
                if (envelope.Kind == CouchEnvelope.KindSnapshot)
                {
                    what = ":" + (body.TryGetValue("couch", out var mark) ? mark as string : "undefined");
                    if (body.TryGetValue("body", out var inner) && inner is Dictionary<string, object> world) what += ":" + Number(world["n"]);
                }
                else if (envelope.Kind == CouchEnvelope.KindIntent)
                {
                    what = ":" + Number(body["n"]);
                }
                if (Flag("seqs")) what += $"#{envelope.Seq}";
                See("sent", $"{envelope.Kind}>{to}{what}");
            });
            var connection = new CouchConnection();
            driver = new CouchLobbySession(lobby, connection);
            var started = false;
            void Start()
            {
                var policy = new SessionPolicy { MaxInputPlayers = options.TryGetValue("maxInputPlayers", out var max) ? (int)CouchJson.Trunc(max) : 1 };
                var startOptions = new LobbySessionOptions
                {
                    Transport = Flag("routed") ? CouchLobbySession.TransportRouted : CouchLobbySession.TransportLobby,
                    DropIn = Flag("dropIn"),
                    Policy = policy,
                };
                if (!(options.TryGetValue("provider", out var provider) && provider is bool give && !give)) startOptions.Snapshot = () => new Dictionary<string, object> { ["n"] = 1.0 };
                driver.Start(startOptions);
            }
            driver.Started.On((_, isHost, slot, __, ___) => See("session", $"started:{(isHost ? "host" : "guest")}:{slot}"));
            driver.Stopped.On(reason => See("session", $"stopped:{reason}"));
            driver.PlayerJoined.On((id, slot) => See("slots", $"joined:{id}:{slot}"));
            driver.PlayerLeft.On((id, slot) => See("slots", $"left:{id}:{slot}"));
            driver.LocalSlotChanged.On((_, to) => See("slots", $"mine:{to}"));
            driver.SnapshotReceived.On(body => See("snapshots", body.TryGetValue("n", out var n) ? Number(n) : "undefined"));
            driver.HeldIntentsDropped.On((count, reason) => See("dropped", $"intents:{count}:{reason}"));
            driver.StateMovesDropped.On((count, reason) => See("dropped", $"moves:{count}:{reason}"));
            driver.StateReplayed.On((key, _) => See("replayed", key));
            connection.StateChanged.On((state, reason) =>
            {
                // A new match's connection starts connecting: told, or only read from `is`.
                if (state != CouchConnectionWords.StateConnecting) See("state", reason != "" ? $"{state}:{reason}" : state);
                if (state == CouchConnectionWords.StateEnded && options.TryGetValue("onEnded", out var onEnded) && (onEnded as string) == "restart") Start();
            });
            connection.PlayerStateChanged.On((id, state) => See("players", $"{id}:{state}"));
            connection.Poll(now);
            connection.Bind(lobby, Flag("web"), null, false);
            driver.Poll(now);

            var steps = (List<object>)scenario["steps"];
            for (var i = 0; i < steps.Count; i++)
            {
                var step = (Dictionary<string, object>)steps[i];
                var keys = step.Keys.Where(k => k != "expect" && k != "is").ToList();
                var action = keys.Count > 0 ? keys[0] : "";
                if (keys.Count != 1 || !Actions.Contains(action))
                {
                    problems.Add($"step {i}: not one known action ({string.Join(", ", keys)})");
                    break;
                }
                var value = step[action];
                switch (action)
                {
                    case "start":
                        Start();
                        started = true;
                        break;
                    case "stop":
                        driver.Stop();
                        break;
                    case "fail":
                        connection.Fail();
                        break;
                    case "roster":
                        lobby.SetRows(Rows((List<object>)value));
                        break;
                    case "wait":
                        for (long t = 0; t < CouchJson.Trunc(value); t += PollMs)
                        {
                            now += PollMs;
                            driver.Poll(now);
                            connection.Poll(now);
                        }
                        break;
                    case "frame":
                    {
                        var f = (Dictionary<string, object>)value;
                        var at = f["epoch"] is string ? epoch : CouchJson.Trunc(f["epoch"]);
                        var envelope = CouchEnvelope.Make((string)f["kind"], at, CouchJson.Trunc(f["seq"]), (Dictionary<string, object>)CouchJson.Copy(f["body"]));
                        lobby.Receive(CouchJson.Parse(CouchJson.Stringify(CouchEnvelope.ToJsonFrame(envelope))), (string)f["from"]);
                        break;
                    }
                    case "snapshot":
                        driver.SendSnapshot(new Dictionary<string, object> { ["n"] = CouchJson.ToDouble(value) });
                        break;
                    case "intent":
                        if (!driver.SendIntent(new Dictionary<string, object> { ["n"] = CouchJson.ToDouble(value) })) See("refused", $"intent:{Number(value)}");
                        break;
                    case "state":
                        if (!driver.SendState((string)value, 1.0)) See("refused", $"state:{value}");
                        break;
                }
                var state = started ? connection.State : "";
                Observed.Add(new Dictionary<string, object> { ["expect"] = seen.Cast<object>().ToList(), ["is"] = state });
                var expect = step.TryGetValue("expect", out var e) && e is List<object> list ? list.Cast<string>().ToList() : null;
                if (expect == null || !expect.SequenceEqual(seen)) problems.Add($"step {i} ({action}): expected {Show(expect)}, saw {Show(seen)}");
                var expectIs = step.TryGetValue("is", out var expectState) ? expectState as string : null;
                if (expectIs != state) problems.Add($"step {i} ({action}): expected the connection {expectIs}, it is {state}");
                seen.Clear();
            }
            driver.Stop();
            return problems;
        }

        private static string Show(List<string> list) => list == null ? "nothing" : CouchJson.Stringify(list.Cast<object>().ToList());

        private static string Number(object value) => CouchJson.Stringify(value);

        private static List<CouchRow> Rows(List<object> raw)
        {
            return raw.Cast<Dictionary<string, object>>().Select(r => new CouchRow(
                (string)r["userId"],
                ((string)r["userId"]).ToUpperInvariant(),
                (string)r["role"],
                (int)CouchJson.Trunc(r["controllerSlot"]),
                (string)r["status"])).ToList();
        }
    }

    /// <summary>The lobby, scripted: it hands the driver the rows and frames the scenario gives, and reports what the driver sends.</summary>
    private sealed class ScriptedLobby : INetLobby
    {
        private readonly string id;
        private List<CouchRow> rows;
        private readonly Action<object, CouchTarget> sent;
        private readonly List<Action<IReadOnlyList<CouchRow>>> rowHandlers = new List<Action<IReadOnlyList<CouchRow>>>();
        private readonly List<Action<string, object, string>> eventHandlers = new List<Action<string, object, string>>();

        public ScriptedLobby(string id, List<CouchRow> rows, Action<object, CouchTarget> sent)
        {
            this.id = id;
            this.rows = rows;
            this.sent = sent;
        }

        public bool IsAvailable() => true;
        public IReadOnlyList<CouchRow> Players() => rows.ToList();
        public CouchRow Me() => rows.FirstOrDefault(r => r.UserId == id);
        public CouchRow Host() => rows.FirstOrDefault(r => r.Role == "host");
        public IReadOnlyList<CouchRow> Guests() => rows.Where(r => r.Role == "guest").ToList();
        public bool IsHost() => Me()?.Role == "host";

        public bool SendNet(object data, CouchTarget target)
        {
            sent(CouchJson.Parse(CouchJson.Stringify(data)), target);
            return true;
        }

        public void Send(string eventName, object data, CouchTarget target) { }

        public Action OnAny(Action<string, object, string> handler)
        {
            eventHandlers.Add(handler);
            return () => eventHandlers.Remove(handler);
        }

        public Action OnPlayersChanged(Action<IReadOnlyList<CouchRow>> handler)
        {
            rowHandlers.Add(handler);
            return () => rowHandlers.Remove(handler);
        }

        public void SetRows(List<CouchRow> next)
        {
            rows = next;
            foreach (var h in rowHandlers.ToArray()) h(Players());
        }

        public void Receive(object data, string sender)
        {
            foreach (var h in eventHandlers.ToArray()) h(CouchLobbyEvents.Net, data, sender);
        }
    }
}
