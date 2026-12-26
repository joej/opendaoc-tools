// AdminHost -- a drop-in OpenDAoC script that lets operator tools read and change the RUNNING server.
//
// Design: docs/design/admin-host.md. Requests arrive as one JSON object per line on a Unix domain
// socket (mode 0600, so only the server's own user can connect: ssh is the authentication):
//
//   {"id":"7","actor":"joe","op":"player.spec.set","args":{"name":"LabChar","spec":"Slash","level":5}}
//   {"id":"7","ok":true,"result":{...}}      or      {"id":"7","ok":false,"error":{"code":"...","message":"..."}}
//
// An edit to a character that isn't in the world can be queued (queue=true) and is applied when the
// character next enters the world: docs/design/admin-host-queued-edits.md. Pending edits are kept in
// admin-pending.json next to the socket. Moving a player and setting money: docs/design/admin-host-move-money.md.
// Revive, items and level: docs/design/admin-host-revive-items-level.md. Admin spawns (NPCs, boats,
// rams; never saved): docs/design/admin-host-spawns.md. Kick, mute, announcements and the appeal
// queue: docs/design/admin-host-moderation.md. Privilege level: docs/design/admin-host-privilege.md.
//
// Packet capture (every packet one account sends and receives, for a set time; the player is told):
// docs/design/admin-host-packets.md. It records chat too, so a shard that installs this file should say
// in its terms of use that traffic may be logged for diagnostics.
//
// Test-only ops live in their own files (server-scripts/admin-host-test/), installed only on test
// servers. Each is a part of this partial class and adds its ops through AddOps; without one, the
// partial methods below compile to nothing.
//
// Every operation runs on the game loop: the host posts one action per tick to ClientService, whose
// posted actions finish before any client's packets for that tick are handled. Every change is
// audited, one JSON line per request in logs/admin-host.jsonl.
//
// Install: copy this file into the server's scripts/ folder and restart. Socket path:
// <server root>/admin.sock, or the OPENDAOC_ADMIN_SOCKET environment variable. Client: tools/adminctl.py.
//
// Only System.* types that Core itself loads are used: a script that references an assembly Core
// hasn't loaded at script-compile time (System.Text.Json, Newtonsoft.Json) breaks script compilation
// for the whole server. Hence the small JSON reader and writer at the end of this file.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DOL.AI;
using DOL.AI.Brain;
using DOL.Database;
using DOL.Events;
using DOL.GS;
using DOL.GS.PacketHandler;
using DOL.GS.ServerProperties;
using DOL.Language;

namespace OpenDaocTools.Scripts
{
    public static partial class AdminHost
    {
        private static readonly DOL.Logging.Logger log = DOL.Logging.LoggerManager.Create(typeof(AdminHost));

        private const int MaxLineBytes = 64 * 1024;
        private const int MaxConnections = 8;
        private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(5);

        private static Socket _listener;
        private static string _socketPath;
        private static string _auditPath;
        private static string _pendingPath;
        private static List<Dictionary<string, object>> _pending; // null: the store couldn't be read
        private static readonly DOLEventHandler _onGameEntered = OnGameEntered;
        private static readonly object _auditLock = new();
        private static int _connections;
        private static volatile bool _stopping;

        // ---- lifecycle ---------------------------------------------------------------------------

        [GameServerStartedEvent]
        public static void OnServerStarted(DOLEvent e, object sender, EventArgs args)
        {
            if (OperatingSystem.IsWindows())
            {
                // The socket's file mode is the access control, and Windows can't set one.
                log.Warn("AdminHost not started: it needs a Unix file mode on its socket (Linux or macOS)");
                return;
            }

            try
            {
                string root = GameServer.Instance.Configuration.RootDirectory;
                _socketPath = Environment.GetEnvironmentVariable("OPENDAOC_ADMIN_SOCKET");
                if (string.IsNullOrWhiteSpace(_socketPath))
                    _socketPath = Path.Combine(root, "admin.sock");
                Directory.CreateDirectory(Path.Combine(root, "logs"));
                _auditPath = Path.Combine(root, "logs", "admin-host.jsonl");
                _pendingPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_socketPath)), "admin-pending.json");
                LoadPending();
                int core = Ops.Count;
                AddOps(Ops);
                if (Ops.Count > core)
                    log.Warn("AdminHost test-only ops loaded: " + string.Join(", ", Ops.Keys.Skip(core)));
                GameEventMgr.AddHandler(GamePlayerEvent.GameEntered, _onGameEntered);

                if (File.Exists(_socketPath))
                    File.Delete(_socketPath); // left over from a crash; a live server would hold it open

                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
                // Restrict before Listen(): nobody can connect until the socket listens.
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                _listener.Listen(MaxConnections);

                var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "AdminHost" };
                thread.Start();
                log.Info("AdminHost listening on " + _socketPath + " (audit: " + _auditPath + ", pending: " + _pendingPath + ")");
            }
            catch (Exception ex)
            {
                // Never take the server down: without the host it runs as before.
                log.Error("AdminHost failed to start; the server runs without it", ex);
            }
        }

        [GameServerStoppedEvent]
        public static void OnServerStopped(DOLEvent e, object sender, EventArgs args)
        {
            _stopping = true;
            try { StopExtras(); } catch { }
            try { StopCaptures(); } catch { }
            try { GameEventMgr.RemoveHandler(GamePlayerEvent.GameEntered, _onGameEntered); } catch { }
            try { _listener?.Close(); } catch { }
            try { if (_socketPath != null && File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
        }

        private static void AcceptLoop()
        {
            while (!_stopping)
            {
                Socket conn;
                try { conn = _listener.Accept(); }
                catch (Exception) { if (_stopping) return; continue; }

                if (Interlocked.Increment(ref _connections) > MaxConnections)
                {
                    Interlocked.Decrement(ref _connections);
                    try { conn.Close(); } catch { }
                    continue;
                }

                new Thread(() => Serve(conn)) { IsBackground = true, Name = "AdminHost conn" }.Start();
            }
        }

        // ---- one connection ----------------------------------------------------------------------

        private static void Serve(Socket conn)
        {
            int peerUid = PeerUid(conn);
            try
            {
                using var stream = new NetworkStream(conn, ownsSocket: true);
                var buffer = new List<byte>();
                var chunk = new byte[4096];
                bool overlong = false;

                while (!_stopping)
                {
                    int n = stream.Read(chunk, 0, chunk.Length);
                    if (n <= 0) return;

                    for (int i = 0; i < n; i++)
                    {
                        if (chunk[i] != (byte) '\n')
                        {
                            if (buffer.Count < MaxLineBytes) buffer.Add(chunk[i]);
                            else overlong = true;
                            continue;
                        }

                        string line = Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
                        buffer.Clear();
                        string reply = overlong
                            ? Error(null, "bad_request", "line longer than " + MaxLineBytes + " bytes")
                            : Handle(line, peerUid);
                        overlong = false;
                        if (reply == null) continue; // blank line

                        byte[] bytes = Encoding.UTF8.GetBytes(reply + "\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
            {
                // client went away
            }
            catch (Exception ex)
            {
                log.Error("AdminHost connection failed", ex);
            }
            finally
            {
                Interlocked.Decrement(ref _connections);
            }
        }

        // SO_PEERCRED (Linux): struct ucred { pid_t pid; uid_t uid; gid_t gid; }. -1 where unavailable.
        private static int PeerUid(Socket s)
        {
            try
            {
                var cred = new byte[12];
                int len = s.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred);
                return len >= 8 ? BitConverter.ToInt32(cred, 4) : -1;
            }
            catch { return -1; }
        }

        // ---- one request -------------------------------------------------------------------------

        private sealed class OpError : Exception
        {
            public readonly string Code;
            public OpError(string code, string message) : base(message) { Code = code; }
        }

        private sealed class Request
        {
            public object Id;
            public string Actor;
            public string Op;
            public Dictionary<string, object> Args;
            public int PeerUid;
        }

        private static string Handle(string line, int peerUid)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;

            Request req;
            try
            {
                if (Json.Parse(line) is not Dictionary<string, object> obj)
                    return Error(null, "bad_request", "expected a JSON object");
                req = new Request
                {
                    Id = obj.TryGetValue("id", out var id) ? id : null,
                    Actor = obj.TryGetValue("actor", out var a) ? a as string : null,
                    Op = obj.TryGetValue("op", out var op) ? op as string : null,
                    Args = obj.TryGetValue("args", out var ar) && ar is Dictionary<string, object> d ? d : new(),
                    PeerUid = peerUid,
                };
            }
            catch (FormatException ex)
            {
                return Error(null, "bad_request", "invalid JSON: " + ex.Message);
            }

            if (string.IsNullOrEmpty(req.Op))
                return Error(req.Id, "bad_request", "missing \"op\"");
            if (!Ops.TryGetValue(req.Op, out var spec))
                return Error(req.Id, "unknown_op", "unknown op '" + req.Op + "'; known: " + string.Join(", ", Ops.Keys));

            Job job = new(() => spec.Run(req));
            Enqueue(job);

            if (!job.Done.Wait(JobTimeout))
            {
                // Not started yet: it never will be. Already running: its result (and audit line) still lands.
                bool cancelled = job.TryCancel();
                return Error(req.Id, "timeout", cancelled
                    ? "the game loop didn't run the request within " + JobTimeout.TotalSeconds + " s; nothing was changed"
                    : "the request is still running on the game loop; check the audit log for its result");
            }

            if (job.Failure is OpError oe)
                return Error(req.Id, oe.Code, oe.Message);
            if (job.Failure != null)
            {
                log.Error("AdminHost op " + req.Op + " failed", job.Failure);
                return Error(req.Id, "failed", job.Failure.GetType().Name + ": " + job.Failure.Message);
            }

            return Json.Write(new Dictionary<string, object> { ["id"] = req.Id, ["ok"] = true, ["result"] = job.Result });
        }

        private static string Error(object id, string code, string message) =>
            Json.Write(new Dictionary<string, object>
            {
                ["id"] = id, ["ok"] = false,
                ["error"] = new Dictionary<string, object> { ["code"] = code, ["message"] = message },
            });

        // ---- running on the game loop ------------------------------------------------------------

        private sealed class Job
        {
            private readonly Func<object> _work;
            private int _state; // 0 queued, 1 running, 2 cancelled
            public readonly ManualResetEventSlim Done = new(false);
            public object Result;
            public Exception Failure;

            public Job(Func<object> work) { _work = work; }

            public bool TryCancel() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;

            public void Run()
            {
                if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return; // cancelled by a timeout
                try { Result = _work(); }
                catch (Exception ex) { Failure = ex; }
                finally { Done.Set(); }
            }
        }

        private static readonly ConcurrentQueue<Job> _jobs = new();
        private static int _drainPosted;

        private static void Enqueue(Job job)
        {
            _jobs.Enqueue(job);
            // One posted action per tick: posted actions run in parallel with each other, so the host
            // keeps its own requests in order by draining its queue inside a single action.
            if (Interlocked.CompareExchange(ref _drainPosted, 1, 0) == 0)
                ClientService.Instance.Post(static _ => Drain(), 0);
        }

        private static void Drain()
        {
            Volatile.Write(ref _drainPosted, 0);
            int count = _jobs.Count; // later arrivals wait for the next tick's drain
            for (int i = 0; i < count && _jobs.TryDequeue(out Job job); i++)
                job.Run();
            if (!_jobs.IsEmpty && Interlocked.CompareExchange(ref _drainPosted, 1, 0) == 0)
                ClientService.Instance.Post(static _ => Drain(), 0);
        }

        // ---- operations --------------------------------------------------------------------------

        private sealed class OpSpec
        {
            public Func<Request, object> Run;
        }

        private static readonly Dictionary<string, OpSpec> Ops = new()
        {
            ["server.status"] = new OpSpec { Run = ServerStatus },
            ["player.list"] = new OpSpec { Run = PlayerList },
            ["player.get"] = new OpSpec { Run = PlayerGet },
            ["player.spec.set"] = new OpSpec { Run = PlayerSpecSet },
            ["player.move"] = new OpSpec { Run = PlayerMove },
            ["player.money.set"] = new OpSpec { Run = PlayerMoneySet },
            ["player.revive"] = new OpSpec { Run = PlayerRevive },
            ["player.item.set"] = new OpSpec { Run = PlayerItemSet },
            ["player.level.set"] = new OpSpec { Run = PlayerLevelSet },
            ["player.pending"] = new OpSpec { Run = PlayerPending },
            ["player.pending.cancel"] = new OpSpec { Run = PlayerPendingCancel },
            ["cache.reload"] = new OpSpec { Run = CacheReload },
            ["server.property.get"] = new OpSpec { Run = ServerPropertyGet },
            ["server.property.set"] = new OpSpec { Run = ServerPropertySet },
            ["player.kick"] = new OpSpec { Run = PlayerKick },
            ["player.mute"] = new OpSpec { Run = PlayerMute },
            ["player.priv.set"] = new OpSpec { Run = PlayerPrivSet },
            ["player.stealth.set"] = new OpSpec { Run = PlayerStealthSet },
            ["server.announce"] = new OpSpec { Run = ServerAnnounce },
            ["appeal.list"] = new OpSpec { Run = AppealList },
            ["appeal.close"] = new OpSpec { Run = AppealClose },
            ["spawn.npc"] = new OpSpec { Run = SpawnNpc },
            ["spawn.boat"] = new OpSpec { Run = SpawnBoat },
            ["spawn.ram"] = new OpSpec { Run = SpawnRam },
            ["spawn.list"] = new OpSpec { Run = SpawnList },
            ["spawn.delete"] = new OpSpec { Run = SpawnDelete },
            ["spawn.board"] = new OpSpec { Run = SpawnBoard },
            ["spawn.unboard"] = new OpSpec { Run = SpawnUnboard },
            ["spawn.path"] = new OpSpec { Run = SpawnPath },
            ["spawn.stop"] = new OpSpec { Run = SpawnStop },
            ["weather.get"] = new OpSpec { Run = WeatherGet },
            ["weather.start"] = new OpSpec { Run = WeatherStart },
            ["weather.stop"] = new OpSpec { Run = WeatherStop },
            ["weather.restart"] = new OpSpec { Run = WeatherRestart },
            ["packet.capture.start"] = new OpSpec { Run = CaptureStart },
            ["packet.capture.get"] = new OpSpec { Run = CaptureGet },
            ["packet.capture.stop"] = new OpSpec { Run = CaptureStop },
            ["packet.capture.list"] = new OpSpec { Run = CaptureList },
            ["packet.capture.delete"] = new OpSpec { Run = CaptureDelete },
        };

        // Implemented by the test-only files, if installed.
        static partial void AddOps(Dictionary<string, OpSpec> ops);
        static partial void StopExtras();

        private static object ServerStatus(Request req)
        {
            GameServer gs = GameServer.Instance;
            List<GamePlayer> players = ClientService.Instance.GetPlayers();
            return new Dictionary<string, object>
            {
                ["name"] = gs.Configuration.ServerName,
                ["status"] = gs.ServerStatus.ToString(),
                ["startedAt"] = gs.StartupTime.ToUniversalTime().ToString("o"),
                ["uptimeSeconds"] = (long) (DateTime.Now - gs.StartupTime).TotalSeconds,
                ["playersOnline"] = players.Count,
            };
        }

        private static object PlayerList(Request req) =>
            ClientService.Instance.GetPlayers()
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => (object) new Dictionary<string, object>
                {
                    ["name"] = p.Name,
                    ["account"] = p.Client?.Account?.Name,
                    ["level"] = (int) p.Level,
                    ["class"] = p.CharacterClass?.Name,
                    ["realm"] = RealmName(p.Realm),
                    ["inWorld"] = p.EnteredGame,
                    ["region"] = (int) p.CurrentRegionID,
                    ["zone"] = p.CurrentZone?.Description,
                })
                .ToList();

        private static object PlayerGet(Request req)
        {
            GamePlayer p = OnlinePlayer(req);
            var position = Pos(p.CurrentRegionID, p.X, p.Y, p.Z, p.Heading);
            position["zone"] = p.CurrentZone?.Description;

            List<object> inventory;
            lock (p.Inventory.Lock)
                inventory = p.Inventory.AllItems
                    .Where(i => i != null)
                    .OrderBy(i => i.SlotPosition)
                    .Select(i => (object) new Dictionary<string, object>
                    {
                        ["slot"] = i.SlotPosition, ["id"] = i.Id_nb, ["name"] = i.Name, ["count"] = i.Count,
                    })
                    .ToList();

            List<object> effects = p.effectListComponent.GetEffects()
                .Select(e => (object) new Dictionary<string, object>
                {
                    ["name"] = e.Name,
                    ["type"] = e.EffectType.ToString(),
                    ["spell"] = e.SpellHandler?.Spell?.Name,
                    ["icon"] = (int) e.Icon,
                    ["remainingMs"] = e.GetRemainingTimeForClient(), // 0: no duration
                })
                .ToList();

            long money = p.GetCurrentMoney();
            return new Dictionary<string, object>
            {
                ["name"] = p.Name,
                ["account"] = p.Client?.Account?.Name,
                ["privLevel"] = (int?) p.Client?.Account?.PrivLevel,
                ["stealthed"] = p.IsStealthed,
                ["hiding"] = Hiding(p),
                ["level"] = (int) p.Level,
                ["class"] = p.CharacterClass?.Name,
                ["realm"] = RealmName(p.Realm),
                ["clientState"] = p.Client?.ClientState.ToString(),
                ["linkDead"] = p.Client?.ClientState == GameClient.eClientState.Linkdead,
                ["position"] = position,
                ["alive"] = p.IsAlive,
                ["health"] = p.Health, ["maxHealth"] = p.MaxHealth,
                ["mana"] = p.Mana, ["maxMana"] = p.MaxMana,
                ["endurance"] = p.Endurance, ["maxEndurance"] = p.MaxEndurance,
                ["money"] = money,
                ["moneyText"] = Money.GetString(money),
                ["realmPoints"] = p.RealmPoints,
                // Core's VerifySpecPoints respecs an ordinary player whose total is negative; the
                // client's own points update reads it the same way, so reading it here adds no risk.
                ["specPoints"] = p.SkillSpecialtyPoints,
                ["specs"] = p.GetSpecList()
                    .Select(s => (object) new Dictionary<string, object>
                    {
                        ["key"] = s.KeyName, ["name"] = s.Name, ["level"] = s.Level, ["trainable"] = s.Trainable,
                    })
                    .ToList(),
                ["inventory"] = inventory,
                ["effects"] = effects,
            };
        }

        // In the world: set it now. Not in the world and queue=true: check it against the saved
        // character, queue it, and apply it through SetSpec when the character enters the world
        // (docs/design/admin-host-queued-edits.md).
        private static object PlayerSpecSet(Request req)
        {
            string name = StringArg(req, "name");
            string specName = StringArg(req, "spec");
            int level = IntArg(req, "level");
            bool queue = BoolArg(req, "queue", false);

            GamePlayer p = InWorld(name);
            if (p != null)
            {
                object result = SetSpec(p, specName, level, out int before, out bool changed);
                if (changed) Audit(req, before, level, result);
                return result;
            }

            if (!queue)
                throw new OpError("not_online", name + " is not online (queue=true applies it at their next login)");
            return QueueSpec(req, name, specName, level);
        }

        // Same calls as Core's trainer (commands/playercommands/train.cs), minus the trainer window.
        private static object SetSpec(GamePlayer p, string specName, int level, out int before, out bool changed)
        {
            changed = false;
            Specialization spec = p.GetSpecializationByName(specName);
            if (spec == null)
                throw new OpError("not_found", p.Name + " has no spec '" + specName + "'");
            if (!spec.Trainable)
                throw new OpError("invalid", "'" + spec.KeyName + "' is not a trainable spec");
            if (level < 1 || level > p.BaseLevel)
                throw new OpError("invalid", "level must be 1 to " + p.BaseLevel + " (the player's level)");

            before = spec.Level;
            if (level == before)
                return SpecResult(p, spec, before, saved: false, changed: false);

            if (level > before)
            {
                // Spec points are computed, not stored. Core's VerifySpecPoints respecs ALL lines of an
                // ordinary player whose total goes negative, so check the cost before changing anything.
                int available = p.SkillSpecialtyPoints;
                int cost = UsedPoints(p, spec, level) - UsedPoints(p, spec, before);
                if (cost > available)
                    throw new OpError("invalid", "raising " + spec.KeyName + " from " + before + " to " + level +
                        " costs " + cost + " spec points; " + p.Name + " has " + available);
            }

            spec.Level = level;
            if (level > before)
                p.CharacterClass.OnSkillTrained(p, spec);
            p.RefreshSpecDependantSkills(true);
            p.Out.SendUpdatePoints();
            p.Out.SendUpdatePlayer();
            p.Out.SendCharResistsUpdate();
            p.Out.SendCharStatsUpdate();
            p.Out.SendUpdatePlayerSkills(true);
            p.Out.SendMessage("An administrator set your " + spec.Name + " to " + level + ".",
                eChatType.CT_Important, eChatLoc.CL_SystemWindow);
            p.SaveIntoDatabase();

            changed = true;
            return SpecResult(p, spec, before, saved: true, changed: true);
        }

        // Region, x, y, z and an optional heading (0-4095; default: keep the current one).
        private static object PlayerMove(Request req)
        {
            string name = StringArg(req, "name");
            int region = IntArg(req, "region"), x = IntArg(req, "x"), y = IntArg(req, "y"), z = IntArg(req, "z");
            int? heading = OptIntArg(req, "heading");
            bool queue = BoolArg(req, "queue", false);
            CheckPosition(region, x, y, heading);

            GamePlayer p = InWorld(name);
            if (p != null)
            {
                object result = Move(p, region, x, y, z, heading, out object before, out object after, out bool changed);
                if (changed) Audit(req, before, after, result);
                return result;
            }

            if (!queue)
                throw new OpError("not_online", name + " is not online (queue=true applies it at their next login)");
            DbCoreCharacter ch = SavedCharacter(name);
            var args = new Dictionary<string, object>
            {
                ["region"] = (double) region, ["x"] = (double) x, ["y"] = (double) y, ["z"] = (double) z,
            };
            if (heading != null) args["heading"] = (double) heading.Value;
            Dictionary<string, object> pending = QueueEdit(req, ch, args, _ => true, out string replaced);

            // The saved Direction can carry a flag above the 12 heading bits (lab: 7212 for heading 3116).
            var saved = Pos(ch.Region, ch.Xpos, ch.Ypos, ch.Zpos, ch.Direction & 0xFFF);
            var to = Pos(region, x, y, z, 0);
            to["heading"] = heading; // null: keep the heading the character has after login
            var queued = new Dictionary<string, object>
            {
                ["queued"] = true, ["pendingId"] = pending["id"], ["name"] = ch.Name, ["saved"] = saved, ["to"] = to,
                ["replaced"] = replaced,
                ["note"] = "applied once the character is in the world: it appears at the saved position, then moves",
            };
            Audit(req, saved, to, queued, "queued");
            return queued;
        }

        // GamePlayer.MoveTo, as /jump uses it: it checks the server rules, handles houses, steeds, siege
        // weapons and pets, and sends the region change or the jump. The position is then saved at once.
        private static object Move(GamePlayer p, int region, int x, int y, int z, int? heading,
            out object before, out object after, out bool changed)
        {
            CheckPosition(region, x, y, heading);
            before = Pos(p.CurrentRegionID, p.X, p.Y, p.Z, p.Heading);
            ushort h = (ushort) (heading ?? p.Heading);
            bool regionChanged = p.CurrentRegionID != region;
            changed = regionChanged || p.X != x || p.Y != y || p.Z != z || p.Heading != h;

            if (changed)
            {
                if (!p.MoveTo((ushort) region, x, y, z, h))
                    throw new OpError("invalid", "Core refused the move: the server rules don't let " + p.Name +
                        " into region " + region + ", or the player couldn't leave their region");
                p.Out.SendMessage("An administrator moved you.", eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                p.SaveIntoDatabase();
            }

            after = Pos(region, x, y, z, h);
            return new Dictionary<string, object>
            {
                ["name"] = p.Name, ["before"] = before, ["after"] = after, ["changed"] = changed,
                ["regionChanged"] = changed && regionChanged, ["saved"] = changed,
            };
        }

        // An absolute amount: args.amount in copper, or any of mithril, platinum, gold, silver, copper.
        private static object PlayerMoneySet(Request req)
        {
            string name = StringArg(req, "name");
            long amount = MoneyArg(req);
            bool queue = BoolArg(req, "queue", false);

            GamePlayer p = InWorld(name);
            if (p != null)
            {
                object result = SetMoney(p, amount, out long before, out bool changed);
                if (changed) Audit(req, before, amount, result);
                return result;
            }

            if (!queue)
                throw new OpError("not_online", name + " is not online (queue=true applies it at their next login)");
            DbCoreCharacter ch = SavedCharacter(name);
            Dictionary<string, object> pending = QueueEdit(req, ch,
                new Dictionary<string, object> { ["amount"] = (double) amount }, _ => true, out string replaced);
            long saved = SavedMoney(ch);
            var queued = new Dictionary<string, object>
            {
                ["queued"] = true, ["pendingId"] = pending["id"], ["name"] = ch.Name,
                ["saved"] = saved, ["amount"] = amount, ["amountText"] = Money.GetString(amount), ["replaced"] = replaced,
                ["note"] = "money is shared by the account's characters in one realm; this applies when " + ch.Name +
                           " enters the world",
            };
            Audit(req, saved, amount, queued, "queued");
            return queued;
        }

        // AddMoney and RemoveMoney send the money update; SaveIntoDatabase writes accountxmoney.
        private static object SetMoney(GamePlayer p, long amount, out long before, out bool changed)
        {
            before = p.GetCurrentMoney();
            changed = amount != before;
            if (changed)
            {
                if (amount > before)
                    p.AddMoney(amount - before);
                else if (!p.RemoveMoney(before - amount))
                    throw new OpError("failed", "Core refused to remove " + (before - amount) + " copper");
                p.Out.SendMessage("An administrator set your money to " + Money.GetString(amount) + ".",
                    eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                p.SaveIntoDatabase();
            }

            long after = p.GetCurrentMoney();
            return new Dictionary<string, object>
            {
                ["name"] = p.Name, ["before"] = before, ["after"] = after, ["afterText"] = Money.GetString(after),
                ["changed"] = changed, ["saved"] = changed,
            };
        }

        // Online only: being dead doesn't outlast a session. A dead player is raised where they lie, as a
        // resurrection spell does it but at full health, power and endurance and without resurrection
        // illness. A living one is healed, as /heal does. clearPenalty also ends resurrection illness,
        // restores constitution lost at death and resets the death count (which scales the next death's
        // penalty). It doesn't give back experience: Core records the loss it meant to take
        // (DEATH_EXP_LOSS_PROPERTY), not what it took after stopping at the start of the level, so giving
        // that back could add experience that was never lost.
        private static object PlayerRevive(Request req)
        {
            GamePlayer p = OnlinePlayer(req);
            bool clearPenalty = BoolArg(req, "clearPenalty", false);
            bool wasDead = !p.IsAlive;
            int conRestored = 0, illnessEnded = 0, deathCount = p.DeathCount;

            // First, so that the heal below fills the maximum health the restored constitution gives.
            if (clearPenalty)
            {
                foreach (ECSGameEffect effect in p.effectListComponent.GetEffects())
                {
                    if (effect.EffectType is eEffect.ResurrectionIllness or eEffect.RvrResurrectionIllness)
                    {
                        effect.End();
                        illnessEnded++;
                    }
                }
                conRestored = p.TotalConstitutionLostAtDeath;
                if (conRestored > 0)
                {
                    p.TotalConstitutionLostAtDeath = 0; // as the healer NPC does
                    p.Out.SendCharStatsUpdate();
                }
                p.DeathCount = 0;
            }

            if (wasDead)
            {
                // Constitution is only charged when the player releases; a resurrection never charges it.
                p.TempProperties.RemoveProperty(GamePlayer.DEATH_CONSTITUTION_LOSS_PROPERTY);
                // OnRevive (registered at death) skips resurrection illness when this is 0, and unregisters itself.
                p.TempProperties.SetProperty(GamePlayer.RESURRECT_REZ_SICK_EFFECTIVENESS, 0.0);
                p.Notify(GamePlayerEvent.Revive, p);
                p.Health = p.MaxHealth;
                p.Mana = p.MaxMana;
                p.Endurance = p.MaxEndurance;
                p.StopReleaseTimer();
                p.Out.SendPlayerRevive(p);
                p.StartPowerRegeneration();
                p.StartEnduranceRegeneration();
            }
            else
            {
                p.Health = p.MaxHealth;
                p.Mana = p.MaxMana;
                p.Endurance = p.MaxEndurance;
            }


            p.Out.SendMessage(wasDead ? "An administrator revived you." : "An administrator healed you.",
                eChatType.CT_Important, eChatLoc.CL_SystemWindow);
            p.SaveIntoDatabase();

            var result = new Dictionary<string, object>
            {
                ["name"] = p.Name, ["wasDead"] = wasDead, ["alive"] = p.IsAlive,
                ["health"] = p.Health, ["mana"] = p.Mana, ["endurance"] = p.Endurance,
                ["conRestored"] = conRestored, ["illnessEnded"] = illnessEnded,
                ["deathCount"] = (int) p.DeathCount, ["deathCountBefore"] = deathCount,
            };
            Audit(req, wasDead ? "dead" : "alive", "alive", result);
            return result;
        }

        // The count of one item template in the backpack, set to an absolute number: items are added
        // (stacked where they fit) as a merchant sale adds them, or removed as Core removes a template.
        private static object PlayerItemSet(Request req)
        {
            string name = StringArg(req, "name");
            DbItemTemplate template = ItemTemplate(StringArg(req, "id"));
            int count = IntArg(req, "count");
            if (count < 0 || count > MaxItemCount)
                throw new OpError("invalid", "count must be 0 to " + MaxItemCount);
            bool queue = BoolArg(req, "queue", false);

            GamePlayer p = InWorld(name);
            if (p != null)
            {
                object result = SetItems(p, template, count, out int before, out bool changed);
                if (changed) Audit(req, before, count, result);
                return result;
            }

            if (!queue)
                throw new OpError("not_online", name + " is not online (queue=true applies it at their next login)");
            DbCoreCharacter ch = SavedCharacter(name);
            Dictionary<string, object> pending = QueueEdit(req, ch,
                new Dictionary<string, object> { ["id"] = template.Id_nb, ["count"] = (double) count },
                a => Get(a, "id") is string k && k.Equals(template.Id_nb, StringComparison.OrdinalIgnoreCase), out string replaced);
            int saved = SavedItemCount(ch, template.Id_nb);
            var queued = new Dictionary<string, object>
            {
                ["queued"] = true, ["pendingId"] = pending["id"], ["name"] = ch.Name, ["id"] = template.Id_nb,
                ["item"] = template.Name, ["saved"] = saved, ["count"] = count, ["replaced"] = replaced,
                ["note"] = "whether the items fit in the backpack is checked when they are applied",
            };
            Audit(req, saved, count, queued, "queued");
            return queued;
        }

        // A backpack of 40 slots, each holding at most one full stack.
        private const int MaxItemCount = 40 * 1000;

        private static object SetItems(GamePlayer p, DbItemTemplate template, int count, out int before, out bool changed)
        {
            const eInventorySlot first = eInventorySlot.FirstBackpack, last = eInventorySlot.LastBackpack;
            before = p.Inventory.CountItemTemplate(template.Id_nb, first, last);
            changed = count != before;
            if (count > before)
            {
                // All or nothing: AddTemplate checks that everything fits before it adds anything.
                if (!p.Inventory.AddTemplate(GameInventoryItem.Create(template), count - before, first, last))
                    throw new OpError("invalid", "adding " + (count - before) + " " + template.Name + " doesn't fit in " +
                        p.Name + "'s backpack (" + p.Inventory.CountSlots(false, first, last) + " free slots)");
                InventoryLogging.LogInventoryAction("(admin host)", p, eInventoryActionType.Other, template, count - before);
            }
            else if (count < before)
            {
                if (!p.Inventory.RemoveTemplate(template.Id_nb, before - count, first, last))
                    throw new OpError("failed", "Core refused to remove " + (before - count) + " " + template.Name);
                InventoryLogging.LogInventoryAction(p, "(admin host)", eInventoryActionType.Other, template, before - count);
            }

            if (changed)
            {
                p.Out.SendMessage("An administrator set your " + template.Name + " to " + count + ".",
                    eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                p.SaveIntoDatabase();
            }
            return new Dictionary<string, object>
            {
                ["name"] = p.Name, ["id"] = template.Id_nb, ["item"] = template.Name, ["before"] = before,
                ["after"] = p.Inventory.CountItemTemplate(template.Id_nb, first, last), ["changed"] = changed, ["saved"] = changed,
            };
        }

        private static DbItemTemplate ItemTemplate(string id) =>
            GameServer.Database.FindObjectByKey<DbItemTemplate>(id)
            ?? throw new OpError("not_found", "no item template '" + id + "'");

        private static int SavedItemCount(DbCoreCharacter ch, string id) =>
            DOLDB<DbInventoryItem>.SelectObjects(DB.Column("OwnerID").IsEqualTo(ch.ObjectId).And(DB.Column("ITemplate_Id").IsEqualTo(id)))
                .Where(i => i.SlotPosition >= (int) eInventorySlot.FirstBackpack && i.SlotPosition <= (int) eInventorySlot.LastBackpack)
                .Sum(i => i.Count);

        // As the GM command /player level does it: raising sets Level, which runs Core's level-up (stats,
        // spec points, abilities); lowering first resets the character to level 1, which respecs every
        // line and realm ability, then raises it. Experience is set to the start of the new level.
        private static object PlayerLevelSet(Request req)
        {
            string name = StringArg(req, "name");
            int level = IntArg(req, "level");
            if (level < 1 || level > GamePlayer.MAX_LEVEL)
                throw new OpError("invalid", "level must be 1 to " + GamePlayer.MAX_LEVEL);
            bool queue = BoolArg(req, "queue", false);

            GamePlayer p = InWorld(name);
            if (p != null)
            {
                object result = SetLevel(p, level, out int before, out bool changed);
                if (changed) Audit(req, before, level, result);
                return result;
            }

            if (!queue)
                throw new OpError("not_online", name + " is not online (queue=true applies it at their next login)");
            DbCoreCharacter ch = SavedCharacter(name);
            Dictionary<string, object> pending = QueueEdit(req, ch,
                new Dictionary<string, object> { ["level"] = (double) level }, _ => true, out string replaced);
            var queued = new Dictionary<string, object>
            {
                ["queued"] = true, ["pendingId"] = pending["id"], ["name"] = ch.Name, ["saved"] = ch.Level,
                ["level"] = level, ["replaced"] = replaced,
                ["note"] = level < ch.Level ? "lowering a level respecs every line and realm ability" : null,
            };
            Audit(req, ch.Level, level, queued, "queued");
            return queued;
        }

        private static object SetLevel(GamePlayer p, int level, out int before, out bool changed)
        {
            before = p.Level;
            changed = level != before;
            bool respecced = level < before;
            if (changed)
            {
                if (respecced)
                    p.Reset();
                if (level > p.Level)
                    p.Level = (byte) level;
                p.Experience = p.ExperienceForCurrentLevel;
                p.IsLevelSecondStage = false;

                p.RefreshSpecDependantSkills(true);
                p.Out.SendUpdatePlayer();
                p.Out.SendUpdatePoints();
                p.Out.SendCharStatsUpdate();
                p.Out.SendCharResistsUpdate();
                p.Out.SendUpdatePlayerSkills(true);
                p.Out.SendMessage("An administrator set your level to " + level + (respecced ? "; your skills were respecced." : "."),
                    eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                p.SaveIntoDatabase();
            }
            return new Dictionary<string, object>
            {
                ["name"] = p.Name, ["before"] = before, ["after"] = (int) p.Level, ["changed"] = changed,
                ["respecced"] = changed && respecced, ["specPoints"] = p.SkillSpecialtyPoints, ["saved"] = changed,
            };
        }

        // ---- queued edits to characters that aren't in the world ---------------------------------
        // The store is a list of JSON objects in <socket dir>/admin-pending.json. Only jobs on the
        // game loop (Drain) read or write it, so it needs no lock.

        private static object QueueSpec(Request req, string name, string specName, int level)
        {
            DbCoreCharacter ch = SavedCharacter(name);

            // Match against the saved specs first: SkillBase.GetSpecialization throws on an unknown key
            // in Core 0ac41d443 (it dereferences the result before its null check).
            int savedLevel = 0;
            string key = null;
            foreach (string entry in Util.SplitCSV(ch.SerializedSpecs ?? ""))
            {
                string[] kv = entry.Split('|');
                if (kv.Length >= 2 && kv[0].Equals(specName, StringComparison.OrdinalIgnoreCase))
                {
                    key = kv[0];
                    int.TryParse(kv[1], out savedLevel);
                    break;
                }
            }
            if (key == null)
                throw new OpError("not_found", ch.Name + " has no saved spec '" + specName + "'");
            Specialization spec = SkillBase.GetSpecialization(key, false);
            if (spec == null || !spec.Trainable)
                throw new OpError("invalid", "'" + key + "' is not a trainable spec");
            // A queued level change applies before spec edits at login, so check against it if there is one.
            int charLevel = ch.Level;
            Dictionary<string, object> queuedLevel = _pending?.FirstOrDefault(e =>
                (string) e["characterId"] == ch.ObjectId && (string) e["op"] == "player.level.set");
            if (queuedLevel != null && ((Dictionary<string, object>) queuedLevel["args"])["level"] is double ql)
                charLevel = (int) ql;
            if (level < 1 || level > charLevel)
                throw new OpError("invalid", "level must be 1 to " + charLevel + (queuedLevel != null
                    ? " (the character's queued level)" : " (the character's level)"));

            Dictionary<string, object> pending = QueueEdit(req, ch,
                new Dictionary<string, object> { ["spec"] = key, ["level"] = (double) level },
                a => Get(a, "spec") is string k && k.Equals(key, StringComparison.OrdinalIgnoreCase), out string replaced);

            var result = new Dictionary<string, object>
            {
                ["queued"] = true, ["pendingId"] = pending["id"], ["name"] = ch.Name, ["spec"] = key,
                ["savedLevel"] = savedLevel, ["level"] = level, ["replaced"] = replaced,
            };
            Audit(req, savedLevel, level, result, "queued");
            return result;
        }

        // Adds one pending edit. An edit for the same character and op whose args match sameTarget
        // replaces the older one and keeps its place in the order.
        private static Dictionary<string, object> QueueEdit(Request req, DbCoreCharacter ch, Dictionary<string, object> args,
            Func<Dictionary<string, object>, bool> sameTarget, out string replaced)
        {
            List<Dictionary<string, object>> store = PendingStore();
            replaced = null;
            int at = store.FindIndex(e => (string) e["characterId"] == ch.ObjectId && (string) e["op"] == req.Op &&
                sameTarget((Dictionary<string, object>) e["args"]));
            var pending = new Dictionary<string, object>
            {
                ["id"] = NewPendingId(store),
                ["characterId"] = ch.ObjectId,
                ["name"] = ch.Name,
                ["op"] = req.Op,
                ["args"] = args,
                ["queuedAt"] = DateTime.UtcNow.ToString("o"),
                ["actor"] = req.Actor,
                ["peerUid"] = (double) req.PeerUid,
            };
            var previous = new List<Dictionary<string, object>>(store);
            if (at >= 0)
            {
                replaced = (string) store[at]["id"];
                store[at] = pending;
            }
            else
                store.Add(pending);
            SavePendingOrRollBack(previous);
            return pending;
        }

        private static DbCoreCharacter SavedCharacter(string name)
        {
            PendingStore(); // refuse before the lookup if queued edits are off
            return DOLDB<DbCoreCharacter>.SelectObject(DB.Column("Name").IsEqualTo(name))
                ?? throw new OpError("not_found", "no character named " + name);
        }

        // The realm's money as the next login will load it: accountxmoney, else the character's own columns.
        private static long SavedMoney(DbCoreCharacter ch)
        {
            DbAccount account = DOLDB<DbAccount>.SelectObject(DB.Column("Name").IsEqualTo(ch.AccountName));
            DbAccountXMoney row = account == null ? null : DOLDB<DbAccountXMoney>.SelectObject(
                DB.Column("AccountID").IsEqualTo(account.ObjectId).And(DB.Column("Realm").IsEqualTo(ch.Realm)));
            return row != null
                ? Money.GetMoney(row.Mithril, row.Platinum, row.Gold, row.Silver, row.Copper)
                : Money.GetMoney(ch.Mithril, ch.Platinum, ch.Gold, ch.Silver, ch.Copper);
        }

        // GameEntered fires inside the player-init packet handler, on a client-packet thread: only enqueue.
        private static void OnGameEntered(DOLEvent e, object sender, EventArgs args)
        {
            if (sender is GamePlayer p)
                Enqueue(new Job(() => { CaptureNoticeOnEnter(p); ApplyPending(p); return null; }));
        }

        private static void ApplyPending(GamePlayer p)
        {
            if (_pending == null || p.DBCharacter == null) return;
            string id = p.DBCharacter.ObjectId;
            // In queue order, except: a level change first (spec edits are checked against the level, and
            // lowering one respecs), and moves last (a move to another region takes the player out of the world).
            List<Dictionary<string, object>> mine = _pending.Where(e => (string) e["characterId"] == id)
                .OrderBy(e => (string) e["op"] switch { "player.level.set" => 0, "player.move" => 2, _ => 1 }).ToList();
            if (mine.Count == 0) return;
            if (p.ObjectState != GameObject.eObjectState.Active || !p.EnteredGame) return; // gone again: keep them

            foreach (Dictionary<string, object> entry in mine)
            {
                var req = new Request
                {
                    Id = entry["id"], Actor = entry.TryGetValue("actor", out var a) ? a as string : null,
                    Op = (string) entry["op"], Args = (Dictionary<string, object>) entry["args"],
                    PeerUid = entry.TryGetValue("peerUid", out var u) && u is double d ? (int) d : -1,
                };
                try
                {
                    // Edits set absolute values: if the server stops after this save but before the store
                    // is rewritten, applying the entry again at the next login changes nothing.
                    object before, after, result;
                    switch (req.Op)
                    {
                        case "player.spec.set":
                            int level = IntArg(req, "level");
                            result = SetSpec(p, StringArg(req, "spec"), level, out int specBefore, out _);
                            before = specBefore;
                            after = level;
                            break;
                        case "player.move":
                            result = Move(p, IntArg(req, "region"), IntArg(req, "x"), IntArg(req, "y"), IntArg(req, "z"),
                                OptIntArg(req, "heading"), out before, out after, out _);
                            break;
                        case "player.money.set":
                            long amount = MoneyArg(req);
                            result = SetMoney(p, amount, out long moneyBefore, out _);
                            before = moneyBefore;
                            after = amount;
                            break;
                        case "player.item.set":
                            int count = IntArg(req, "count");
                            result = SetItems(p, ItemTemplate(StringArg(req, "id")), count, out int itemsBefore, out _);
                            before = itemsBefore;
                            after = count;
                            break;
                        case "player.level.set":
                            int newLevel = IntArg(req, "level");
                            result = SetLevel(p, newLevel, out int levelBefore, out _);
                            before = levelBefore;
                            after = newLevel;
                            break;
                        default:
                            throw new OpError("invalid", "no way to apply a queued '" + req.Op + "'");
                    }
                    Audit(req, before, after, result, "applied");
                }
                catch (OpError oe)
                {
                    log.Warn("AdminHost pending " + req.Id + " for " + p.Name + " refused at login: " + oe.Message);
                    Audit(req, null, null, new Dictionary<string, object> { ["code"] = oe.Code, ["message"] = oe.Message },
                        "refused at login");
                }
                catch (Exception ex)
                {
                    log.Error("AdminHost pending " + req.Id + " for " + p.Name + " failed", ex);
                    Audit(req, null, null, new Dictionary<string, object> { ["code"] = "failed", ["message"] = ex.Message },
                        "failed at login");
                }
                _pending.Remove(entry);
            }
            SavePending();
        }

        private static object PlayerPending(Request req)
        {
            List<Dictionary<string, object>> store = PendingStore();
            string name = req.Args.TryGetValue("name", out object n) ? n as string : null;
            return store.Where(e => name == null || ((string) e["name"]).Equals(name, StringComparison.OrdinalIgnoreCase))
                .Cast<object>().ToList();
        }

        private static object PlayerPendingCancel(Request req)
        {
            List<Dictionary<string, object>> store = PendingStore();
            string id = StringArg(req, "id");
            Dictionary<string, object> entry = store.FirstOrDefault(e => (string) e["id"] == id);
            if (entry == null)
                throw new OpError("not_found", "no pending edit '" + id + "'");
            var previous = new List<Dictionary<string, object>>(store);
            store.Remove(entry);
            SavePendingOrRollBack(previous);
            var result = new Dictionary<string, object> { ["cancelled"] = entry };
            Audit(req, entry, null, result, "cancelled");
            return result;
        }

        private static List<Dictionary<string, object>> PendingStore() =>
            _pending ?? throw new OpError("failed", "the pending store " + _pendingPath +
                " could not be read at startup; fix or move it and restart (see the server log)");

        private static string NewPendingId(List<Dictionary<string, object>> store)
        {
            while (true)
            {
                string id = "p-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!store.Any(e => (string) e["id"] == id)) return id;
            }
        }

        private static void LoadPending()
        {
            try
            {
                if (!File.Exists(_pendingPath)) { _pending = new(); return; }
                if (Json.Parse(File.ReadAllText(_pendingPath)) is not List<object> list)
                    throw new FormatException("expected a JSON array");
                var store = new List<Dictionary<string, object>>();
                foreach (object o in list)
                {
                    if (o is not Dictionary<string, object> e || Get(e, "id") is not string ||
                        Get(e, "characterId") is not string || Get(e, "name") is not string ||
                        Get(e, "op") is not string || Get(e, "args") is not Dictionary<string, object>)
                        throw new FormatException("an entry lacks id, characterId, name, op or args");
                    store.Add(e);
                }
                _pending = store;
                if (store.Count > 0) log.Info("AdminHost: " + store.Count + " pending edit(s) in " + _pendingPath);
            }
            catch (Exception ex)
            {
                // Leave the file alone, and refuse queue ops, rather than overwrite edits we couldn't read.
                _pending = null;
                log.Error("AdminHost could not read the pending store " + _pendingPath + "; queued edits are off", ex);
            }
        }

        // Write to a temporary file and rename it over the store, so a crash leaves the old or the new list.
        private static void SavePending()
        {
            string tmp = _pendingPath + ".tmp";
            File.WriteAllText(tmp, Json.Write(_pending) + "\n");
            if (!OperatingSystem.IsWindows()) // the host never starts there; this keeps the analyzer quiet
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _pendingPath, overwrite: true);
        }

        private static void SavePendingOrRollBack(List<Dictionary<string, object>> previous)
        {
            try { SavePending(); }
            catch (Exception ex)
            {
                _pending.Clear();
                _pending.AddRange(previous);
                log.Error("AdminHost could not write the pending store " + _pendingPath, ex);
                throw new OpError("failed", "could not write the pending store: " + ex.Message);
            }
        }

        // A trainable spec's share of used points, as VerifySpecPoints counts it (GamePlayer.cs).
        private static int UsedPoints(GamePlayer p, Specialization spec, int level)
        {
            int saved = spec.Level;
            try
            {
                spec.Level = level; // GetAutoTrainPoints(spec, 0) reads spec.Level; mode 0 has no side effects
                return (level * (level + 1) - 2) / 2 - p.GetAutoTrainPoints(spec, 0);
            }
            finally { spec.Level = saved; }
        }

        private static object SpecResult(GamePlayer p, Specialization spec, int before, bool saved, bool changed) =>
            new Dictionary<string, object>
            {
                ["name"] = p.Name, ["spec"] = spec.KeyName, ["before"] = before, ["after"] = spec.Level,
                ["changed"] = changed, ["specPoints"] = p.SkillSpecialtyPoints, ["saved"] = saved,
            };

        // ---- server properties ---------------------------------------------------------------------

        /// <summary>Text properties whose values are never returned or audited, only whether they are set.</summary>
        private static readonly System.Text.RegularExpressions.Regex SecretKey =
            new("token|password|passwd|secret|api_?key|webhook", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>Values Core or a script reads only at startup: a change is saved but applies at restart.</summary>
        private static readonly Dictionary<string, string> RestartNotes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["registry_token"] = "the registry heartbeat reads its token at start; version 0.8.0 and later also " +
                                 "re-read it after the registry rejects the old one, within 10 minutes",
        };

        /// <summary>
        /// One server property: what it is (from its <c>[ServerProperty]</c> attribute), its live value and its
        /// saved value. A secret's values are replaced by "set (n characters)" or "not set".
        /// </summary>
        private static Dictionary<string, object> PropertyInfo(ServerPropertyAttribute att, FieldInfo field, DbServerProperty row)
        {
            bool secret = IsSecret(att);
            string live = PropertyText(field.GetValue(null));
            var d = new Dictionary<string, object>
            {
                ["key"] = att.Key,
                ["category"] = att.Category,
                ["description"] = att.Description,
                ["type"] = att.DefaultValue.GetType().Name,
                ["default"] = secret ? Masked(PropertyText(att.DefaultValue)) : PropertyText(att.DefaultValue),
                ["value"] = secret ? Masked(live) : live,
                ["readOnly"] = field.IsInitOnly,
            };
            // The saved row differs from the live value until a refresh or restart (or if it doesn't convert).
            if (row.IsPersisted && row.Value != live)
                d["savedValue"] = secret ? Masked(row.Value) : row.Value;
            if (secret)
                d["secret"] = true;
            if (RestartNotes.TryGetValue(att.Key, out string note))
                d["note"] = note;
            return d;
        }

        private static bool IsSecret(ServerPropertyAttribute att) => att.DefaultValue is string && SecretKey.IsMatch(att.Key);

        private static string Masked(string v) => string.IsNullOrEmpty(v) ? "not set" : "set (" + v.Length + " characters)";

        /// <summary>A value as Core writes it to the database: invariant culture, bools as True/False.</summary>
        private static string PropertyText(object v) => v switch
        {
            null => "",
            double d => d.ToString(CultureInfo.InvariantCulture),
            float f => f.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture),
        };

        /// <summary>
        /// Read server properties. One of: <c>key</c> (exact), <c>category</c>, or <c>match</c> (text in the key
        /// or description). With none, the categories and how many properties each has.
        /// </summary>
        private static object ServerPropertyGet(Request req)
        {
            string key = OptStringArg(req, "key"), category = OptStringArg(req, "category"), match = OptStringArg(req, "match");
            var all = Properties.AllDomainProperties;

            if (key != null)
            {
                if (!all.TryGetValue(key, out var p))
                    p = all.Values.FirstOrDefault(t => t.Item1.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                        ?? throw new OpError("not_found", "no server property '" + key + "'");
                return PropertyInfo(p.Item1, p.Item2, p.Item3);
            }
            if (category == null && match == null)
                return all.Values.GroupBy(t => t.Item1.Category).OrderBy(g => g.Key)
                    .Select(g => (object) new Dictionary<string, object> { ["category"] = g.Key, ["count"] = g.Count() })
                    .ToList();

            return all.Values
                .Where(t => category == null || t.Item1.Category.Equals(category, StringComparison.OrdinalIgnoreCase))
                .Where(t => match == null || t.Item1.Key.Contains(match, StringComparison.OrdinalIgnoreCase)
                                          || (t.Item1.Description ?? "").Contains(match, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.Item1.Key)
                .Select(t => (object) PropertyInfo(t.Item1, t.Item2, t.Item3))
                .ToList();
        }

        /// <summary>
        /// Set one server property: <c>key</c>, <c>value</c> (converted to the property's type, as Core does at
        /// load), <c>reason</c>. Saves the database row, then reloads every property as
        /// <c>/serverproperties refresh</c> does, so the value is live at once for code that reads it each time.
        /// </summary>
        private static object ServerPropertySet(Request req)
        {
            string key = StringArg(req, "key");
            if (!req.Args.TryGetValue("value", out object raw) || raw == null || raw is Dictionary<string, object> || raw is List<object>)
                throw new OpError("bad_request", "args.value is required (text, a number, or true/false)");
            string value = raw is bool b ? (b ? "True" : "False") : Convert.ToString(raw, CultureInfo.InvariantCulture);
            string reason = StringArg(req, "reason").Trim();
            if (reason.Length == 0)
                throw new OpError("bad_request", "args.reason is empty");

            var all = Properties.AllDomainProperties;
            var p = all.Values.FirstOrDefault(t => t.Item1.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                    ?? throw new OpError("not_found", "no server property '" + key + "'");
            (ServerPropertyAttribute att, FieldInfo field, DbServerProperty row) = p;
            if (field.IsInitOnly)
                throw new OpError("read_only", key + " is read-only: Core never changes it after startup");

            Type type = att.DefaultValue.GetType();
            try
            {
                Convert.ChangeType(value, type, CultureInfo.GetCultureInfo("en-US").NumberFormat);
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
            {
                throw new OpError("invalid", key + " is a " + type.Name + "; '" + (IsSecret(att) ? "(secret)" : value) +
                                             "' doesn't convert to one");
            }

            var before = PropertyInfo(att, field, row);
            bool changed = row.Value != value;
            row.Value = value;
            if (row.IsPersisted)
                GameServer.Database.SaveObject(row);
            else
                GameServer.Database.AddObject(row);
            Properties.Refresh();

            var after = PropertyInfo(att, field, row);
            after["changed"] = changed;
            after["reason"] = reason;
            if (IsSecret(att))
                req.Args["value"] = Masked(value); // the audit line records the request's args: never a secret
            Audit(req, before, after, after);
            return after;
        }

        private static object CacheReload(Request req)
        {
            string what = StringArg(req, "what").ToLowerInvariant();
            string note = null;
            switch (what)
            {
                case "loot-templates": LootGeneratorTemplate.ReloadLootTemplates(); break;
                case "loot-mobtemplates": LootGeneratorMobTemplate.ReloadLootTemplates(); break;
                case "loot-otd": LootGeneratorOneTimeDrop.ReloadLootOTD(); break;
                case "quests": GameObject.FillDataQuestCache(); break;
                case "npctemplates": NpcTemplateMgr.Reload(); break;
                case "spells": SkillBase.ReloadSpells(); SkillBase.ReloadSpellLines(); break;
                case "properties":
                    Properties.Refresh();
                    note = "some properties are copied into static fields when their class loads and change only " +
                           "at restart (the ROG_* item-generation settings and the server-list login, in Core 0ac41d443)";
                    break;
                case "item":
                    string id = StringArg(req, "id");
                    if (!GameServer.Database.UpdateInCache<DbItemTemplate>(id))
                        throw new OpError("not_found", "no item template '" + id + "' in the database");
                    break;
                default:
                    throw new OpError("bad_request", "what must be one of: loot-templates, loot-mobtemplates, loot-otd, " +
                        "quests, npctemplates, spells, properties, item");
            }

            var result = new Dictionary<string, object> { ["reloaded"] = what };
            if (what == "item") result["id"] = req.Args["id"];
            if (note != null) result["note"] = note;
            Audit(req, null, null, result);
            return result;
        }

        // ---- moderation: kick, mute, announce, appeals -------------------------------------------
        // Each does what Core's GM command does (/kick, /mute, /announce, /gmappeal close), with the
        // actor in place of the GM's name. Design: docs/design/admin-host-moderation.md.

        private static string Staff(Request req) => string.IsNullOrEmpty(req.Actor) ? "admin" : req.Actor;

        // A logged-in client: by character (in the world) or by account (also at the character screen).
        private static GameClient LoggedInClient(Request req, string what)
        {
            string name = OptStringArg(req, "name"), account = OptStringArg(req, "account");
            if ((name == null) == (account == null))
                throw new OpError("bad_request", "give args.name (a character in the world) or args.account (" + what + ")");
            if (name != null)
                return OnlinePlayer(req).Client;
            GameClient c = null;
            try { c = ClientService.Instance.GetClientFromAccountName(account); }
            catch (NullReferenceException) { } // a connection that hasn't logged in has no account yet
            return c ?? throw new OpError("not_online", "account " + account + " is not logged in");
        }

        private static Dictionary<string, object> ClientInfo(GameClient c) => new()
        {
            ["account"] = c.Account?.Name,
            ["name"] = c.Player?.Name,
            ["sessionId"] = (int) c.SessionID,
            ["state"] = c.ClientState.ToString(),
        };

        // Packets reach the socket only at the end of a game-loop tick, so a disconnect in the same tick
        // drops the kick message and the quit packet (Core's /kick has that problem). The kick closes
        // the connection this long after queuing them.
        private const int KickCloseDelayMs = 500;
        // mark=true: for the 60 s link death, players in view see the kicked character as a ghost, and
        // once, a line in the system window and in the middle of the screen.
        private const ushort KickMarkModel = 1676; // ghost
        private const int KickMarkResendMs = 3000; // also reaches players who come into view later
        private const int KickMarkMaxMs = 90_000;

        private static object PlayerKick(Request req)
        {
            GameClient c = LoggedInClient(req, "a logged-in account");
            string message = OptStringArg(req, "message");
            bool force = BoolArg(req, "force", false);
            bool mark = BoolArg(req, "mark", false);
            if (force && mark)
                throw new OpError("bad_request", "mark shows during the 60 s link death, which force=true skips: use one or the other");
            Dictionary<string, object> info = ClientInfo(c);
            GamePlayer p = c.Player;
            bool linkDead = c.ClientState is GameClient.eClientState.Linkdead;
            bool inWorld = p != null && (c.ClientState is GameClient.eClientState.Playing || linkDead);
            if (mark && !inWorld)
                throw new OpError("invalid", "mark needs a character in the world");

            // As /kick: the message in the system and chat windows, the quit packet, then the disconnect.
            // A link-dead client's socket is already closed, so it gets no packets.
            if (!linkDead)
            {
                if (p != null)
                {
                    string text = message ?? LanguageMgr.GetTranslation(c, "GMCommands.Kick.RemovedFromServer");
                    c.Out.SendMessage(text, eChatType.CT_Help, eChatLoc.CL_SystemWindow);
                    c.Out.SendMessage(text, eChatType.CT_Help, eChatLoc.CL_ChatWindow);
                }
                c.Out.SendPlayerQuit(true);
            }

            // Core sends queued packets at the end of the tick, so close later to let them go out. The character
            // screen takes the same path; there the retail client notices the close only when it next sends.
            if (!linkDead)
                new ECSGameTimer(p, _ => { CloseKicked(c, p, force, inWorld, mark); return 0; }, KickCloseDelayMs);
            else
                CloseKicked(c, p, force, inWorld, mark);

            bool removed = !inWorld || force;
            var after = new Dictionary<string, object>(info)
            {
                ["kicked"] = true, ["forced"] = force, ["removed"] = removed,
                ["linkDead"] = inWorld && !removed, ["marked"] = mark,
            };
            Audit(req, new Dictionary<string, object>(info), null, after);
            return after;
        }

        private static void CloseKicked(GameClient c, GamePlayer p, bool force, bool inWorld, bool mark)
        {
            try
            {
                if (c.ClientState is GameClient.eClientState.Disconnected)
                    return; // it quit by itself in the meantime
                if (force && inWorld)
                {
                    // What Core's link-death timer does when its 60 s run out, now: release a dead player,
                    // save, then close the socket and remove the character (GameClient.LinkDeathQuit). This
                    // also ends a link death that never runs out, as when a frozen client keeps sending.
                    if (p.ObjectState == GameObject.eObjectState.Active)
                    {
                        if (!p.IsAlive) p.Release(p.ReleaseType, true);
                        CraftingProgressMgr.FlushAndSaveInstance(p);
                        p.SaveIntoDatabase();
                    }
                    c.LinkDeathQuit();
                    return;
                }

                // A player in the world goes link-dead and quits 60 s later; at the character screen or
                // while entering the world, Core removes the connection at once.
                if (c.ClientState is not (GameClient.eClientState.Linkdead or GameClient.eClientState.Disconnected))
                    c.Disconnect();
                if (mark && p.ObjectState == GameObject.eObjectState.Active)
                    MarkKicked(p);
                else if (mark)
                    log.Info($"AdminHost: kick mark on {p.Name} skipped: {p.ObjectState}");
            }
            catch (Exception e)
            {
                log.Error("AdminHost: closing a kicked client failed", e);
            }
        }

        // Only packets to the players in view: nothing about the character changes or is saved, and the
        // ghost goes when Core removes the character. Players who can't see a stealthed one get nothing.
        private static void MarkKicked(GamePlayer p)
        {
            string text = p.Name + " has been kicked from the server.";
            var viewers = MarkViewers(p);
            log.Info($"AdminHost: kick mark on {p.Name}: {viewers.Count} player(s) in view");
            foreach (GamePlayer v in viewers)
            {
                v.Out.SendMessage(text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                v.Out.SendMessage(text, eChatType.CT_ScreenCenter, eChatLoc.CL_SystemWindow);
            }
            SendKickGhost(p);
            long until = GameLoop.GameLoopTime + KickMarkMaxMs;
            new ECSGameTimer(p, _ =>
            {
                if (p.ObjectState != GameObject.eObjectState.Active || GameLoop.GameLoopTime > until ||
                    p.Client.ClientState is not GameClient.eClientState.Linkdead)
                    return 0;
                SendKickGhost(p);
                return KickMarkResendMs;
            }, KickMarkResendMs);
        }

        // Core's radius lookup fills a list pooled for the tick, so copy it before doing anything else.
        // The stealth check is asked only for a stealthed character.
        private static List<GamePlayer> MarkViewers(GamePlayer p)
        {
            var near = new List<GamePlayer>(p.GetPlayersInRadius(WorldMgr.VISIBILITY_DISTANCE));
            bool stealthed = p.IsStealthed;            return near.Where(v => v != p && (!stealthed || v.CanDetect(p))).ToList();
        }

        private static void SendKickGhost(GamePlayer p)
        {
            foreach (GamePlayer v in MarkViewers(p))
                v.Out.SendModelAndSizeChange(p, KickMarkModel, 0);
        }

        // muted=true|false. Without account=true or args.account it mutes the character until it logs
        // out; with them it mutes the account (every character, saved), which needs no one logged in.
        private static object PlayerMute(Request req)
        {
            if (!req.Args.ContainsKey("muted"))
                throw new OpError("bad_request", "args.muted (true or false) is required");
            bool muted = BoolArg(req, "muted", true);
            string name = OptStringArg(req, "name"), accountName = OptStringArg(req, "account");
            if ((name == null) == (accountName == null))
                throw new OpError("bad_request", "give args.name (a character in the world) or args.account (an account name)");
            bool accountWide = accountName != null || BoolArg(req, "accountWide", false);

            GamePlayer p = name != null ? OnlinePlayer(req) : null;
            GameClient client = p?.Client;
            DbAccount account;
            if (p != null)
                account = client.Account;
            else
            {
                try { client = ClientService.Instance.GetClientFromAccountName(accountName); }
                catch (NullReferenceException) { }
                // A logged-in account's object is the one Core saves: change that one, never a second copy.
                account = client?.Account ?? GameServer.Database.FindObjectByKey<DbAccount>(accountName)
                    ?? throw new OpError("not_found", "no account " + accountName);
                p = client?.Player;
            }

            var before = MuteInfo(account, p);
            bool changed;
            if (accountWide)
            {
                changed = account.IsMuted != muted || (p != null && p.IsMuted != muted);
                account.IsMuted = muted;
                if (p != null) p.IsMuted = muted;
                GameServer.Database.SaveObject(account);
            }
            else
            {
                if (!muted && account.IsMuted)
                    throw new OpError("invalid", "the account is muted; unmute it with accountWide=true (or args.account)");
                changed = p.IsMuted != muted;
                p.IsMuted = muted;
            }

            // As /mute: tell the player, in the staff channel.
            if (changed && p != null && p.ObjectState == GameObject.eObjectState.Active)
            {
                p.Out.SendMessage("You have been " + (muted ? "muted" : "unmuted") + " from public channels by staff member " + Staff(req) + "!",
                    eChatType.CT_Staff, eChatLoc.CL_SystemWindow);
                if (muted && accountWide)
                    p.Out.SendMessage("This mute has been placed on all characters for this account.", eChatType.CT_Staff, eChatLoc.CL_SystemWindow);
            }

            var after = MuteInfo(account, p);
            after["changed"] = changed;
            Audit(req, before, after, after);
            return after;
        }

        private static Dictionary<string, object> MuteInfo(DbAccount account, GamePlayer p) => new()
        {
            ["account"] = account.Name,
            ["accountMuted"] = account.IsMuted,
            ["name"] = p?.Name,
            ["characterMuted"] = p?.IsMuted,
        };

        // An account's privilege level, as /plvl <level> <name>: 1 player, 2 GM, 3 admin. name (any saved
        // character, online or not) or account; a reason is required; 3 also needs confirm=true. The level
        // belongs to the account, so it covers every character on it.
        private static object PlayerPrivSet(Request req)
        {
            int level = IntArg(req, "level");
            if (level is < 1 or > 3)
                throw new OpError("invalid", "level must be 1 (player), 2 (GM) or 3 (admin)");
            string reason = StringArg(req, "reason").Trim();
            if (reason.Length == 0)
                throw new OpError("bad_request", "args.reason is empty");
            if (level == 3 && !BoolArg(req, "confirm", false))
                throw new OpError("confirm_required", "level 3 gives every admin command in game: repeat with confirm=true");

            string name = OptStringArg(req, "name"), accountName = OptStringArg(req, "account");
            if ((name == null) == (accountName == null))
                throw new OpError("bad_request", "give args.name (a character) or args.account (an account name)");
            if (name != null)
                accountName = (InWorld(name)?.Client?.Account?.Name)
                    ?? DOLDB<DbCoreCharacter>.SelectObject(DB.Column("Name").IsEqualTo(name))?.AccountName
                    ?? throw new OpError("not_found", "no character named " + name);

            GameClient client = null;
            try { client = ClientService.Instance.GetClientFromAccountName(accountName); }
            catch (NullReferenceException) { }
            // A logged-in account's object is the one Core reads and saves: change that one, never a second copy.
            DbAccount account = client?.Account ?? GameServer.Database.FindObjectByKey<DbAccount>(accountName)
                ?? throw new OpError("not_found", "no account " + accountName);
            GamePlayer p = client?.Player;
            bool inWorld = p != null && p.EnteredGame && p.ObjectState == GameObject.eObjectState.Active;

            int before = (int) account.PrivLevel;
            var info = new Dictionary<string, object>
            {
                ["account"] = account.Name, ["name"] = inWorld ? p.Name : null, ["inWorld"] = inWorld,
            };
            var beforeInfo = new Dictionary<string, object>(info) { ["level"] = before };
            bool changed = before != level;
            bool unstealthed = false;
            if (changed)
            {
                account.PrivLevel = (uint) level;
                GameServer.Database.SaveObject(account);
                if (inWorld)
                {
                    // What /plvl means to refresh (it refreshes the issuer instead): resend the objects in view,
                    // and the equipment, so the character doesn't show without it.
                    p.PlayerObjectCache.Clear();
                    p.BroadcastEquipmentUpdate();
                    // Core stealths staff only when they enter the world; a demoted one would stay hidden.
                    if (level == 1 && p.IsStealthed)
                    {
                        p.Stealth(false);
                        unstealthed = true;
                    }
                    p.Out.SendMessage(Staff(req) + " has changed your account's privilege level to " + level + "!",
                        eChatType.CT_Staff, eChatLoc.CL_SystemWindow);
                }
            }

            var after = new Dictionary<string, object>(info)
            {
                ["level"] = level, ["changed"] = changed, ["unstealthed"] = unstealthed, ["reason"] = reason,
            };
            Audit(req, beforeInfo, after, after);
            return after;
        }

        // Stealth on or off for a character in the world: the same Stealth call as /gmstealth. Core stealths
        // staff accounts as they enter the world, so there is nothing to queue for an offline character.
        private static object PlayerStealthSet(Request req)
        {
            GamePlayer p = OnlinePlayer(req);
            if (!req.Args.ContainsKey("on"))
                throw new OpError("bad_request", "args.on (true or false) is required");
            bool on = BoolArg(req, "on", false);

            var before = new Dictionary<string, object> { ["name"] = p.Name, ["hiding"] = Hiding(p) };
            bool was = p.IsStealthed;
            if (was != on)
                p.Stealth(on);
            bool now = p.IsStealthed;
            var after = new Dictionary<string, object>
            {
                ["name"] = p.Name, ["account"] = p.Client?.Account?.Name,
                ["on"] = on, ["changed"] = was != now, ["stealthed"] = now, ["hiding"] = Hiding(p),
            };
            // Core refuses stealth while crafting or with a pulsing spell, and says why in the player's log.
            if (now != on)
                after["refused"] = true;
            Audit(req, before, after, after);
            return after;
        }

        // What hides a character, or changes how others see it. Vanish and camouflage work with stealth;
        // wireframe changes how the character is drawn and hides nothing.
        private static Dictionary<string, object> Hiding(GamePlayer p) => new()
        {
            ["stealth"] = p.IsStealthed,
            ["vanish"] = p.effectListComponent.ContainsEffectForEffectType(eEffect.Vanish),
            ["camouflage"] = p.effectListComponent.ContainsEffectForEffectType(eEffect.Camouflage),
            ["wireframe"] = p.IsWireframe,
        };

        // style: log (system window, the default), send (chat window), center (middle of the screen),
        // window (a text window) or confirm (a dialog box). Optional realm (1 to 3) and region filters.
        private static readonly string[] AnnounceStyles = { "log", "send", "center", "window", "confirm" };

        private static object ServerAnnounce(Request req)
        {
            string message = StringArg(req, "message").Trim();
            if (message.Length == 0)
                throw new OpError("invalid", "args.message is empty");
            if (message.Length > 1000)
                throw new OpError("invalid", "args.message is longer than 1000 characters");
            string style = OptStringArg(req, "style") ?? "log";
            if (!AnnounceStyles.Contains(style))
                throw new OpError("invalid", "args.style must be one of " + string.Join(", ", AnnounceStyles));
            int? realm = OptIntArg(req, "realm");
            if (realm is < 1 or > 3)
                throw new OpError("invalid", "args.realm must be 1 (Albion), 2 (Midgard) or 3 (Hibernia)");
            int? region = OptIntArg(req, "region");

            int sent = 0;
            foreach (GamePlayer player in ClientService.Instance.GetPlayers())
            {
                if (realm != null && (int) player.Realm != realm) continue;
                if (region != null && player.CurrentRegionID != region) continue;
                GameClient c = player.Client;
                switch (style)
                {
                    case "log":
                        player.Out.SendMessage(LanguageMgr.GetTranslation(c, "GMCommands.Announce.LogAnnounce", message),
                            eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                        break;
                    case "send":
                        player.Out.SendMessage(LanguageMgr.GetTranslation(c, "GMCommands.Announce.SendAnnounce", message),
                            eChatType.CT_Send, eChatLoc.CL_ChatWindow);
                        break;
                    case "center":
                        player.Out.SendMessage(message, eChatType.CT_ScreenCenter, eChatLoc.CL_SystemWindow);
                        break;
                    case "window":
                        player.Out.SendCustomTextWindow(LanguageMgr.GetTranslation(c, "GMCommands.Announce.WindowAnnounce", Staff(req)),
                            new List<string> { message });
                        break;
                    case "confirm":
                        player.Out.SendDialogBox(eDialogCode.SimpleWarning, 0, 0, 0, 0, eDialogType.Ok, true,
                            LanguageMgr.GetTranslation(c, "GMCommands.Announce.ConfirmAnnounce", Staff(req), message));
                        break;
                }
                sent++;
            }

            var result = new Dictionary<string, object> { ["style"] = style, ["sent"] = sent };
            Audit(req, null, null, result);
            return result;
        }

        private static object AppealList(Request req)
        {
            bool all = BoolArg(req, "all", true);
            var appeals = DOL.GS.Appeal.AppealMgr.GetAppeals(all);
            return new Dictionary<string, object>
            {
                ["enabled"] = !Properties.DISABLE_APPEALSYSTEM,
                ["count"] = DOL.GS.Appeal.AppealMgr.Count,
                ["appeals"] = appeals.OrderByDescending(a => a.Severity).Select(AppealInfo).ToList(),
            };
        }

        // By account, or by the name of the character that made it.
        private static object AppealClose(Request req)
        {
            string name = OptStringArg(req, "name"), account = OptStringArg(req, "account");
            if ((name == null) == (account == null))
                throw new OpError("bad_request", "give args.account or args.name (the character that made the appeal)");
            DbAppeal appeal = account != null
                ? DOL.GS.Appeal.AppealMgr.GetAppealByAccountName(account)
                : DOL.GS.Appeal.AppealMgr.GetAppealByPlayerName(name);
            if (appeal == null)
                throw new OpError("not_found", "no appeal from " + (account ?? name));

            Dictionary<string, object> before = AppealInfo(appeal);
            GamePlayer p = AppealPlayer(appeal);
            // As /gmappeal close and closeoffline: the player (if in the world) and staff are told;
            // Core deletes the row at its next periodic save.
            if (p != null)
                DOL.GS.Appeal.AppealMgr.CloseAppealOnline(Staff(req), p, appeal);
            else
                DOL.GS.Appeal.AppealMgr.CloseAppealOffline(Staff(req), appeal);

            var result = new Dictionary<string, object> { ["closed"] = before, ["playerTold"] = p != null };
            Audit(req, before, null, result);
            return result;
        }

        private static GamePlayer AppealPlayer(DbAppeal appeal)
        {
            GameClient c = null;
            try { c = ClientService.Instance.GetClientFromAccountName(appeal.Account); }
            catch (NullReferenceException) { }
            GamePlayer p = c?.Player;
            return p != null && p.EnteredGame && p.ObjectState == GameObject.eObjectState.Active ? p : null;
        }

        private static Dictionary<string, object> AppealInfo(DbAppeal a) => new()
        {
            ["account"] = a.Account,
            ["name"] = a.Name,
            ["severity"] = a.Severity,
            ["severityName"] = a.SeverityToName,
            ["status"] = a.Status,
            ["time"] = a.Timestamp,
            ["text"] = a.Text,
            ["online"] = AppealPlayer(a) != null,
        };

        // ---- admin spawns ------------------------------------------------------------------------
        // Objects the host puts in the world for a test: a standing NPC, a boat, a siege ram. They are
        // Core's own classes with saving switched off, so they send the client the same packets as the
        // real thing but never reach the database; a restart clears them. The registry lives on the
        // game loop (only Drain touches it); each path runs on its own ECS timer.

        public sealed class AdminSpawnNpc : GameNPC
        {
            public AdminSpawnNpc(ABrain brain) : base(brain) { }
            public override void SaveIntoDatabase() { }
            public override void DeleteFromDatabase() { }
        }

        public sealed class AdminSpawnBoat : GameBoat
        {
            public AdminSpawnBoat(byte type) : base(type) { }
            public override void SaveIntoDatabase() { }
            public override void DeleteFromDatabase() { }
        }

        public sealed class AdminSpawnRam : GameSiegeRam
        {
            public override void SaveIntoDatabase() { }
            public override void DeleteFromDatabase() { }
        }

        private sealed class Spawn
        {
            public string Id, Kind, Actor;
            public DateTime Created;
            public GameNPC Npc;
            // Path state, written by the path timer and read by Drain; the game loop runs them one after the other.
            public List<Point3D> Path;
            public int Next;
            public bool Loop, Finished;
            public short Speed;
            public long Issued;
            public ECSGameTimer Timer;
        }

        private static readonly Dictionary<string, Spawn> _spawns = new();
        private const int MaxSpawns = 50;
        private const int MaxPathPoints = 64;

        // Boat models and the GameBoat type that sets their seats, as GameBoat.LoadFromDatabase maps them.
        private static readonly Dictionary<int, byte> BoatTypes = new()
        {
            [1616] = 0, [2648] = 1, [2646] = 2, [2647] = 3, [1615] = 4, [1595] = 5, [1612] = 6, [1613] = 7, [1614] = 8,
        };

        // As SummonSiegeRam sets them, by its spell's damage value.
        private static readonly Dictionary<string, (byte level, string name, ushort model)> RamSizes = new()
        {
            ["mini"] = (0, "mini siege ram", 2605),
            ["light"] = (1, "light siege ram", 2600),
            ["medium"] = (2, "medium siege ram", 2601),
            ["heavy"] = (3, "heavy siege ram", 2602),
        };

        private static object SpawnNpc(Request req)
        {
            string brain = OptStringArg(req, "brain") ?? "none";
            if (brain != "none" && brain != "standard")
                throw new OpError("bad_request", "args.brain must be none (stands still) or standard (Core's mob brain)");
            var npc = new AdminSpawnNpc(brain == "standard" ? new StandardMobBrain() : new BlankBrain())
            {
                Name = OptStringArg(req, "label") ?? "admin spawn",
                Model = (ushort) RangeArg(req, "model", 408, 1, ushort.MaxValue),
                Level = (byte) RangeArg(req, "level", 1, 0, 255),
                Size = (byte) RangeArg(req, "size", 50, 1, 255),
            };
            npc.MaxSpeedBase = (short) RangeArg(req, "speed", 200, 1, 2000);
            if (BoolArg(req, "peace", false)) npc.Flags |= GameNPC.eFlags.PEACE;
            return AddSpawn(req, "npc", npc, 150, 0);
        }

        private static object SpawnBoat(Request req)
        {
            int model = RangeArg(req, "model", 2648, 1, ushort.MaxValue);
            var boat = new AdminSpawnBoat(BoatTypes.TryGetValue(model, out byte type) ? type : (byte) 0)
            {
                Name = OptStringArg(req, "label") ?? "admin boat",
                Model = (ushort) model,
                MaxSpeedBase = (short) RangeArg(req, "speed", 500, 1, 2000),
                OwnerID = string.Empty, // GameBoat refuses a double-click unless OwnerID is empty
            };
            return AddSpawn(req, "boat", boat, 300, null);
        }

        private static object SpawnRam(Request req)
        {
            string size = OptStringArg(req, "size") ?? "light";
            if (!RamSizes.TryGetValue(size, out var r))
                throw new OpError("bad_request", "args.size must be one of " + string.Join(", ", RamSizes.Keys));
            var ram = new AdminSpawnRam { Level = r.level, Name = OptStringArg(req, "label") ?? r.name, Model = r.model };
            return AddSpawn(req, "ram", ram, 150, null);
        }

        // Position: near=<player> (distance in front of them, facing them), or region, x, y, z and heading.
        // Realm: args.realm (0-3), else defaultRealm, else the near player's realm.
        private static object AddSpawn(Request req, string kind, GameNPC npc, int defaultDistance, int? defaultRealm)
        {
            PruneSpawns();
            if (_spawns.Count >= MaxSpawns)
                throw new OpError("invalid", "at most " + MaxSpawns + " admin spawns at once; spawn.delete some first");

            ushort region, heading;
            int x, y, z;
            GamePlayer near = null;
            if (req.Args.ContainsKey("near"))
            {
                string name = StringArg(req, "near");
                near = InWorld(name) ?? throw new OpError("not_online", name + " is not online");
                int distance = RangeArg(req, "distance", defaultDistance, 0, 5000);
                Point2D at = near.GetPointFromHeading(near.Heading, distance);
                (region, x, y, z) = (near.CurrentRegionID, at.X, at.Y, near.Z);
                heading = (ushort) ((near.Heading + 2048) & 0xFFF);
            }
            else
            {
                int rgn = IntArg(req, "region");
                (x, y, z) = (IntArg(req, "x"), IntArg(req, "y"), IntArg(req, "z"));
                int? h = OptIntArg(req, "heading");
                CheckPosition(rgn, x, y, h);
                (region, heading) = ((ushort) rgn, (ushort) (h ?? 0));
            }

            int realm = RangeArg(req, "realm", defaultRealm ?? (int) (near?.Realm ?? 0), 0, 3);
            npc.Realm = (eRealm) realm;
            npc.CurrentRegionID = region;
            (npc.X, npc.Y, npc.Z, npc.Heading) = (x, y, z, heading);
            if (!npc.AddToWorld())
                throw new OpError("failed", "Core didn't add the " + kind + " to the world");

            var s = new Spawn { Id = NewSpawnId(), Kind = kind, Actor = req.Actor, Created = DateTime.UtcNow, Npc = npc };
            _spawns[s.Id] = s;
            var result = SpawnInfo(s);
            Audit(req, null, result, result);
            return result;
        }

        private static object SpawnList(Request req)
        {
            PruneSpawns();
            return new Dictionary<string, object> { ["spawns"] = _spawns.Values.OrderBy(s => s.Created).Select(SpawnInfo).ToList() };
        }

        // id=<spawn id>, or all=true. Riders are put down and a siege weapon's controller let go first.
        private static object SpawnDelete(Request req)
        {
            PruneSpawns();
            List<Spawn> gone = BoolArg(req, "all", false)
                ? _spawns.Values.ToList()
                : new List<Spawn> { SpawnById(req) };
            var deleted = new List<object>();
            foreach (Spawn s in gone)
            {
                var info = SpawnInfo(s);
                StopPath(s, false);
                if (s.Npc is GameSiegeWeapon sw) sw.ReleaseControl();
                s.Npc.Delete();
                _spawns.Remove(s.Id);
                deleted.Add(info);
            }
            var result = new Dictionary<string, object> { ["deleted"] = deleted };
            if (deleted.Count > 0) Audit(req, deleted, null, result);
            return result;
        }

        // Puts a player in a seat of a boat or ram, as a double-click does (GameNPC.Interact). For a ram,
        // control=true (the default) also gives them the siege controls, as summoning one does.
        private static object SpawnBoard(Request req)
        {
            Spawn s = SpawnById(req);
            GameNPC n = s.Npc;
            GamePlayer p = OnlinePlayer(req);
            if (s.Kind == "npc")
                throw new OpError("invalid", s.Id + " is an NPC; only boats and rams have seats");
            if (p.CurrentRegionID != n.CurrentRegionID)
                throw new OpError("invalid", p.Name + " is in region " + p.CurrentRegionID + ", the " + s.Kind + " in " + n.CurrentRegionID);

            bool changed = false;
            if (n.RiderSlot(p) == -1)
            {
                if (n.GetFreeArrayLocation() == -1)
                    throw new OpError("invalid", "every seat of " + s.Id + " is taken (" + n.MAX_PASSENGERS + ")");
                if (p.IsRiding) p.DismountSteed(true);
                if (p.IsOnHorse) p.IsOnHorse = false;
                if (!p.MountSteed(n, true) || p.Steed != n)
                    throw new OpError("failed", "Core didn't seat " + p.Name);
                changed = true;
            }

            if (n is GameSiegeWeapon sw && BoolArg(req, "control", true) && sw.Owner != p)
            {
                sw.TakeControl(p); // tells the player itself when it can't
                changed |= sw.Owner == p;
            }

            var result = new Dictionary<string, object>
            {
                ["name"] = p.Name, ["seat"] = n.RiderSlot(p), ["changed"] = changed, ["spawn"] = SpawnInfo(s),
            };
            if (changed) Audit(req, null, s.Id, result);
            return result;
        }

        private static object SpawnUnboard(Request req)
        {
            GamePlayer p = OnlinePlayer(req);
            GameNPC steed = p.Steed;
            bool controlled = p.SiegeWeapon != null;
            if (controlled) p.SiegeWeapon.ReleaseControl();
            bool dismounted = steed != null && p.DismountSteed(true);
            var result = new Dictionary<string, object>
            {
                ["name"] = p.Name, ["changed"] = dismounted || controlled,
                ["from"] = steed == null ? null : steed.Name + " (object " + steed.ObjectID + ")",
            };
            if (dismounted || controlled) Audit(req, steed?.Name, null, result);
            return result;
        }

        // Moves a spawn through points in a straight line from one to the next (WalkTo: no navmesh, so a boat
        // can cross water). points: "x,y,z;x,y,z" or a JSON array of [x,y,z]. Optional speed and loop.
        private static object SpawnPath(Request req)
        {
            Spawn s = SpawnById(req);
            GameNPC n = s.Npc;
            if (!req.Args.TryGetValue("points", out object raw) || raw == null)
                throw new OpError("bad_request", "args.points is required: \"x,y,z;x,y,z\" or [[x,y,z],...]");
            List<Point3D> points = ParsePoints(raw);
            if (points.Count == 0 || points.Count > MaxPathPoints)
                throw new OpError("invalid", "give 1 to " + MaxPathPoints + " points");
            foreach (Point3D pt in points)
                CheckPosition(n.CurrentRegionID, pt.X, pt.Y, null);
            short speed = (short) RangeArg(req, "speed", n.MaxSpeedBase, 1, 2000);
            bool loop = BoolArg(req, "loop", false);

            StopPath(s, true);
            (s.Path, s.Next, s.Loop, s.Finished, s.Speed) = (points, 0, loop, false, speed);
            n.WalkTo(points[0], speed);
            s.Issued = GameLoop.GameLoopTime;
            s.Timer = new ECSGameTimer(n, _ => PathTick(s), 200);

            var result = SpawnInfo(s);
            Audit(req, null, result, result);
            return result;
        }

        private static object SpawnStop(Request req)
        {
            Spawn s = SpawnById(req);
            bool wasMoving = s.Path != null || s.Npc.IsMoving;
            StopPath(s, true);
            var result = SpawnInfo(s);
            if (wasMoving) Audit(req, null, result, result);
            return result;
        }

        private static int PathTick(Spawn s)
        {
            GameNPC n = s.Npc;
            if (s.Path == null || n.ObjectState != GameObject.eObjectState.Active)
            {
                s.Timer = null;
                return 0;
            }

            Point3D target = s.Path[s.Next];
            if (n.IsWithinRadius(target, 16))
            {
                if (++s.Next >= s.Path.Count)
                {
                    if (!s.Loop)
                    {
                        n.StopMoving();
                        (s.Path, s.Finished, s.Timer) = (null, true, null);
                        return 0;
                    }
                    s.Next = 0;
                }
                n.WalkTo(s.Path[s.Next], s.Speed);
                s.Issued = GameLoop.GameLoopTime;
            }
            else if (!n.IsMoving && GameLoop.GameLoopTime - s.Issued > 1000)
            {
                n.WalkTo(target, s.Speed); // stopped short (something else stopped it): go on
                s.Issued = GameLoop.GameLoopTime;
            }
            return 200;
        }

        private static void StopPath(Spawn s, bool stopMoving)
        {
            s.Timer?.Stop();
            (s.Timer, s.Path) = (null, null);
            if (stopMoving && s.Npc.ObjectState == GameObject.eObjectState.Active) s.Npc.StopMoving();
        }

        private static List<Point3D> ParsePoints(object raw)
        {
            var points = new List<Point3D>();
            IEnumerable<object> items = raw switch
            {
                string text => text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                List<object> list => list,
                _ => throw new OpError("bad_request", "args.points must be a string or an array"),
            };
            foreach (object item in items)
            {
                List<double> c = item switch
                {
                    string t => t.Split(',').Select(v => double.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out double d) ? d : double.NaN).ToList(),
                    List<object> l => l.Select(v => v is double d ? d : double.NaN).ToList(),
                    _ => null,
                };
                if (c == null || c.Count != 3 || c.Any(v => double.IsNaN(v) || v != Math.Floor(v) || v < int.MinValue || v > int.MaxValue))
                    throw new OpError("bad_request", "each point is three whole numbers x,y,z");
                points.Add(new Point3D((int) c[0], (int) c[1], (int) c[2]));
            }
            return points;
        }

        private static Dictionary<string, object> SpawnInfo(Spawn s)
        {
            GameNPC n = s.Npc;
            var info = new Dictionary<string, object>
            {
                ["id"] = s.Id, ["kind"] = s.Kind, ["name"] = n.Name, ["objectId"] = (int) n.ObjectID, ["model"] = (int) n.Model,
                ["level"] = (int) n.Level, ["realm"] = RealmName(n.Realm),
                ["inWorld"] = n.ObjectState == GameObject.eObjectState.Active,
                ["position"] = Pos(n.CurrentRegionID, n.X, n.Y, n.Z, n.Heading),
                ["moving"] = n.IsMoving,
                ["createdBy"] = s.Actor, ["created"] = s.Created.ToString("o"),
            };
            if (s.Kind != "npc")
            {
                info["seats"] = n.MAX_PASSENGERS;
                info["riders"] = n.CurrentRiders.Select(r => (object) r.Name).ToList();
            }
            if (n is GameSiegeWeapon sw) info["controlledBy"] = sw.Owner?.Name;
            if (s.Path != null || s.Finished)
                info["path"] = new Dictionary<string, object>
                {
                    ["points"] = s.Path?.Count, ["next"] = s.Path == null ? null : (object) s.Next, ["loop"] = s.Loop,
                    ["speed"] = (int) s.Speed, ["finished"] = s.Finished,
                };
            return info;
        }

        // Drops spawns that Core removed itself: a ram decays and dies, an empty boat goes after 15 minutes.
        private static void PruneSpawns()
        {
            foreach (string id in _spawns.Where(kv => kv.Value.Npc.ObjectState == GameObject.eObjectState.Deleted)
                         .Select(kv => kv.Key).ToList())
                _spawns.Remove(id);
        }

        private static Spawn SpawnById(Request req)
        {
            string id = StringArg(req, "id");
            PruneSpawns();
            return _spawns.TryGetValue(id, out Spawn s) ? s : throw new OpError("not_found", "no admin spawn " + id + " (spawn.list)");
        }

        private static string NewSpawnId()
        {
            string id;
            do id = "s-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            while (_spawns.ContainsKey(id));
            return id;
        }

        private static string OptStringArg(Request req, string key) =>
            req.Args.TryGetValue(key, out object v) && v != null ? StringArg(req, key) : null;

        private static int RangeArg(Request req, string key, int fallback, int min, int max)
        {
            int v = OptIntArg(req, key) ?? fallback;
            if (v < min || v > max)
                throw new OpError("invalid", "args." + key + " must be " + min + " to " + max);
            return v;
        }

        // ---- helpers -----------------------------------------------------------------------------

        // eRealm has alias names (_FirstPlayerRealm = Albion), so ToString() can't be used.
        private static string RealmName(eRealm realm) => (int) realm switch
        {
            0 => "None", 1 => "Albion", 2 => "Midgard", 3 => "Hibernia", _ => realm.ToString(),
        };

        private static GamePlayer OnlinePlayer(Request req)
        {
            string name = StringArg(req, "name");
            return InWorld(name) ?? throw new OpError("not_online", name + " is not online");
        }

        // A player is findable by name from the end of AddToWorld, while the world-init handler may still
        // be sending its first packets on another thread. Only EnteredGame (set by the player-init
        // handler, just before GameEntered) means it is fully in the world.
        private static GamePlayer InWorld(string name)
        {
            GamePlayer p = ClientService.Instance.GetPlayerByExactName(name);
            return p != null && p.EnteredGame && p.ObjectState == GameObject.eObjectState.Active ? p : null;
        }

        private static object Get(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out object v) ? v : null;

        private static bool BoolArg(Request req, string key, bool fallback)
        {
            if (!req.Args.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is bool b) return b;
            throw new OpError("bad_request", "args." + key + " must be true or false");
        }

        private static string StringArg(Request req, string key)
        {
            if (!req.Args.TryGetValue(key, out object v) || v is not string s || s.Length == 0)
                throw new OpError("bad_request", "args." + key + " (string) is required");
            return s;
        }

        private static int IntArg(Request req, string key)
        {
            if (!req.Args.TryGetValue(key, out object v) || v is not double d || d != Math.Floor(d) ||
                d < int.MinValue || d > int.MaxValue)
                throw new OpError("bad_request", "args." + key + " (integer) is required");
            return (int) d;
        }

        private static int? OptIntArg(Request req, string key) =>
            req.Args.TryGetValue(key, out object v) && v != null ? IntArg(req, key) : null;

        // Money's largest value: Core keeps each denomination modulo its next one (Money.GetMithril: % 1000).
        private static readonly long MaxMoney = Money.GetMoney(999, 999, 999, 99, 99);

        private static long MoneyArg(Request req)
        {
            long total;
            if (req.Args.ContainsKey("amount"))
            {
                if (req.Args["amount"] is not double d || d != Math.Floor(d) || d < 0 || d > MaxMoney)
                    throw new OpError("bad_request", "args.amount must be a whole number of copper, 0 to " + MaxMoney);
                total = (long) d;
            }
            else
            {
                string[] parts = { "mithril", "platinum", "gold", "silver", "copper" };
                if (!parts.Any(req.Args.ContainsKey))
                    throw new OpError("bad_request", "give args.amount (copper) or any of " + string.Join(", ", parts));
                int[] n = parts.Select(k => OptIntArg(req, k) ?? 0).ToArray();
                if (n.Any(v => v < 0))
                    throw new OpError("bad_request", "money parts can't be negative");
                total = Money.GetMoney(n[0], n[1], n[2], n[3], n[4]);
            }
            if (total > MaxMoney)
                throw new OpError("invalid", "at most " + Money.GetString(MaxMoney));
            return total;
        }

        // A position Core can put a player at: a loaded region with a zone under x, y.
        private static void CheckPosition(int region, int x, int y, int? heading)
        {
            Region rgn = region is >= 0 and <= ushort.MaxValue ? WorldMgr.GetRegion((ushort) region) : null;
            if (rgn == null)
                throw new OpError("invalid", "no region " + region + " is loaded");
            if (rgn.GetZone(x, y) == null)
                throw new OpError("invalid", "region " + region + " (" + rgn.Description + ") has no zone at x " + x + ", y " + y);
            if (heading is < 0 or > 4095)
                throw new OpError("invalid", "heading must be 0 to 4095");
        }

        private static Dictionary<string, object> Pos(int region, int x, int y, int z, int heading) => new()
        {
            ["region"] = region, ["x"] = x, ["y"] = y, ["z"] = z, ["heading"] = heading,
        };

        private static void Audit(Request req, object before, object after, object result, string phase = null)
        {
            var entry = new Dictionary<string, object>
            {
                ["time"] = DateTime.UtcNow.ToString("o"),
                ["peerUid"] = req.PeerUid,
                ["actor"] = req.Actor,
                ["op"] = req.Op,
                ["args"] = req.Args,
                ["before"] = before,
                ["after"] = after,
                ["result"] = result,
            };
            if (phase != null) entry["phase"] = phase; // queued, applied, refused at login, failed at login, cancelled
            string line = Json.Write(entry);
            log.Info("AdminHost " + line);
            try
            {
                lock (_auditLock)
                    File.AppendAllText(_auditPath, line + "\n");
            }
            catch (Exception ex)
            {
                log.Error("AdminHost could not write the audit log " + _auditPath, ex);
            }
        }

        // ---- weather -----------------------------------------------------------------------------
        // docs/design/admin-host-weather.md. Core's /weather does the same, but only for the GM's own region.

        // Core's ranges for a random storm (RegionWeather.CreateWeather); a value left out is drawn from these.
        private const int WeatherWidthMin = 25000, WeatherWidthMax = 90000;
        private const int WeatherSpeedMin = 100, WeatherSpeedMax = 700;
        private const int WeatherIntensityMin = 30, WeatherIntensityMax = 110;
        private const int WeatherDiffusionMin = 16000, WeatherDiffusionMax = 32000;

        /// <summary>
        /// <c>weather.get</c>: the storm in one region (<c>region</c>, an id) or in an online player's region
        /// (<c>name</c>, which also says whether the storm covers that player and when it arrives or clears).
        /// With neither, every region with a storm running.
        /// </summary>
        private static object WeatherGet(Request req)
        {
            if (OptStringArg(req, "name") != null || req.Args.ContainsKey("region"))
            {
                RegionWeather w = WeatherTarget(req, out GamePlayer p);
                return WeatherInfo(w, p);
            }
            var running = new List<object>();
            foreach (Region r in WorldMgr.GetAllRegions().OrderBy(r => r.ID))
            {
                RegionWeather w = GameServer.Instance.WorldManager.WeatherManager[r.ID];
                if (w != null && w.StartTime != 0) running.Add(WeatherInfo(w, null));
            }
            return new Dictionary<string, object> { ["running"] = running };
        }

        /// <summary>
        /// <c>weather.start</c>: starts a storm in a region (<c>region</c> or <c>name</c>), replacing any storm there.
        /// With no other arguments it is Core's random storm, which starts at the region's west edge and can take
        /// minutes to reach anyone. <c>over=true</c> (with <c>name</c>) centres the storm on that player, so it covers
        /// them at once. Optional <c>position</c> (X where the storm's front starts), <c>width</c>, <c>speed</c> (game
        /// units a second, eastward), <c>intensity</c> (0 to 120) and <c>diffusion</c> (fog); each value left out is
        /// drawn from Core's random range. Everyone in the region sees the change.
        /// </summary>
        private static object WeatherStart(Request req)
        {
            RegionWeather w = WeatherTarget(req, out GamePlayer p);
            bool over = BoolArg(req, "over", false);
            if (over && p == null)
                throw new OpError("bad_request", "args.over needs args.name (the player to put the storm over)");

            bool custom = over || new[] { "position", "width", "speed", "intensity", "diffusion" }.Any(req.Args.ContainsKey);
            Dictionary<string, object> before = WeatherInfo(w, p);
            bool ok;
            if (!custom)
                ok = GameServer.Instance.WorldManager.WeatherManager.StartWeather(w.Region.ID);
            else
            {
                (uint minX, uint maxX) = WeatherBounds(w.Region);
                int width = RangeArg(req, "width", Util.Random(WeatherWidthMin, WeatherWidthMax), 1000, 1000000);
                // Core divides by the speed it is given (before its own floor of 1), so 0 would throw mid-change.
                int speed = RangeArg(req, "speed", Util.Random(WeatherSpeedMin, WeatherSpeedMax), 1, 5000);
                // Core: "above 120 give weird results".
                int intensity = RangeArg(req, "intensity", Util.Random(WeatherIntensityMin, WeatherIntensityMax), 0, 120);
                int diffusion = RangeArg(req, "diffusion", Util.Random(WeatherDiffusionMin, WeatherDiffusionMax), 0, ushort.MaxValue);
                // A player is inside when front - width < X < front: put the front half a width past them.
                long fallback = over ? (long) p.X + width / 2 : minX;
                // Past maxX + width the storm's end time wraps around (Core uses unsigned arithmetic).
                long position = OptIntArg(req, "position") ?? fallback;
                if (position < 0 || position > (long) maxX + width)
                    throw new OpError("invalid", "args.position must be 0 to " + ((long) maxX + width) +
                        " (the region spans X " + minX + " to " + maxX + ", plus the storm's width)");
                ok = GameServer.Instance.WorldManager.WeatherManager.StartWeather(w.Region.ID, (uint) position, (uint) width,
                    (ushort) speed, (ushort) diffusion, (ushort) intensity);
            }
            if (!ok) throw new OpError("failed", "Core didn't change the weather in region " + w.Region.ID);
            Dictionary<string, object> after = WeatherInfo(w, p);
            Audit(req, before, after, after);
            return after;
        }

        /// <summary><c>weather.stop</c>: clears the storm in a region (<c>region</c> or <c>name</c>). Core's random
        /// weather carries on afterwards (by default a 5% chance every 5 minutes).</summary>
        private static object WeatherStop(Request req)
        {
            RegionWeather w = WeatherTarget(req, out GamePlayer p);
            Dictionary<string, object> before = WeatherInfo(w, p);
            if (!GameServer.Instance.WorldManager.WeatherManager.StopWeather(w.Region.ID))
                throw new OpError("failed", "Core didn't stop the weather in region " + w.Region.ID);
            Dictionary<string, object> after = WeatherInfo(w, p);
            after["changed"] = (bool) before["running"];
            Audit(req, before, after, after);
            return after;
        }

        /// <summary><c>weather.restart</c>: runs the current storm again from its start position, with the same
        /// values. Refused when no storm is running (Core would divide by a speed of 0).</summary>
        private static object WeatherRestart(Request req)
        {
            RegionWeather w = WeatherTarget(req, out GamePlayer p);
            if (w.StartTime == 0)
                throw new OpError("not_running", "no storm is running in region " + w.Region.ID + "; use weather.start");
            Dictionary<string, object> before = WeatherInfo(w, p);
            if (!GameServer.Instance.WorldManager.WeatherManager.RestartWeather(w.Region.ID))
                throw new OpError("failed", "Core didn't restart the weather in region " + w.Region.ID);
            Dictionary<string, object> after = WeatherInfo(w, p);
            Audit(req, before, after, after);
            return after;
        }

        /// <summary>The region's weather from <c>region</c> (an id) or <c>name</c> (an online player, returned in
        /// <paramref name="player"/>). Dungeons and regions without zones have no weather.</summary>
        private static RegionWeather WeatherTarget(Request req, out GamePlayer player)
        {
            bool hasName = OptStringArg(req, "name") != null, hasRegion = req.Args.ContainsKey("region");
            if (hasName == hasRegion)
                throw new OpError("bad_request", "give args.name (an online player) or args.region (a region id)");
            Region region;
            if (hasName)
            {
                player = OnlinePlayer(req);
                region = player.CurrentRegion;
            }
            else
            {
                player = null;
                int id = OptIntArg(req, "region") ?? throw new OpError("invalid", "args.region must be a region id");
                region = id is >= 0 and <= ushort.MaxValue ? WorldMgr.GetRegion((ushort) id) : null;
                if (region == null) throw new OpError("not_found", "no region " + id);
            }
            return GameServer.Instance.WorldManager.WeatherManager[region.ID]
                ?? throw new OpError("not_found", "region " + region.ID + " (" + region.Description +
                    ") has no weather: dungeons and regions without zones have none");
        }

        /// <summary>The X span the weather crosses, as Core computes it (RegionWeather's constructor).</summary>
        private static (uint minX, uint maxX) WeatherBounds(Region r) =>
            ((uint) Math.Max(0, r.Zones.Min(z => z.XOffset)), (uint) Math.Max(0, r.Zones.Max(z => z.XOffset + z.Width)));

        /// <summary>
        /// The storm's state: its values, where its front is now (<c>front</c>; it covers X from <c>front - width</c>
        /// to <c>front</c>), and the seconds left. With a player: their X, whether the storm covers them, and the
        /// seconds until it arrives or clears.
        /// </summary>
        private static Dictionary<string, object> WeatherInfo(RegionWeather w, GamePlayer p)
        {
            (uint minX, uint maxX) = WeatherBounds(w.Region);
            long now = DOL.GS.Scheduler.SimpleScheduler.Ticks;
            var info = new Dictionary<string, object>
            {
                ["region"] = (int) w.Region.ID,
                ["regionName"] = w.Region.Description,
                ["minX"] = minX,
                ["maxX"] = maxX,
                ["running"] = w.StartTime != 0,
            };
            if (w.StartTime == 0) return Player(info);

            long front = w.CurrentPosition(now);
            info["position"] = w.Position;
            info["front"] = front;
            info["width"] = w.Width;
            info["speed"] = w.Speed;
            info["intensity"] = w.Intensity;
            info["diffusion"] = w.FogDiffusion;
            info["durationSeconds"] = w.Duration / 1000;
            info["remainingSeconds"] = Math.Max(0, (w.DueTime - now) / 1000);
            return Player(info);

            Dictionary<string, object> Player(Dictionary<string, object> d)
            {
                if (p == null) return d;
                var me = new Dictionary<string, object> { ["name"] = p.Name, ["x"] = p.X };
                if (w.StartTime != 0)
                {
                    long f = w.CurrentPosition(now), x = p.X;
                    bool inside = x > f - w.Width && x < f;
                    me["inStorm"] = inside;
                    // The band moves east (X rising) at speed units a second.
                    if (!inside && x >= f) me["arrivesInSeconds"] = (x - f) / w.Speed;
                    // Covered until the band's back edge (front - width) passes them.
                    if (inside) me["clearsInSeconds"] = (x - (f - w.Width)) / w.Speed;
                }
                d["player"] = me;
                return d;
            }
        }

        // ---- packet capture ----------------------------------------------------------------------
        // docs/design/admin-host-packets.md.

        private const string TraceLogger = "DOL.GS.PacketTrace";
        private const int MaxRunningCaptures = 4;
        private const int MaxStoredCaptures = 8;
        private static readonly TimeSpan CaptureKeep = TimeSpan.FromHours(1);
        // Core's log lines can arrive a moment after the packet: the rule stays this long after the last capture ends.
        private static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(2);

        // ---- capture state -------------------------------------------------------------------------------

        private sealed class Capture
        {
            public string Id, Account, CreatedBy, StopReason;
            public DateTime Started, Ends;
            public DateTime? Stopped;
            public int Max, Dropped, SkippedTotal;
            public bool Notify;
            /// <summary>Kept opcodes as "dir:XX" keys; null keeps every opcode.</summary>
            public HashSet<string> Include;
            /// <summary>Opcodes not stored, as "dir:XX" keys; null skips none.</summary>
            public HashSet<string> Exclude;
            /// <summary>Lines the filter left out, per "dir:XX" key; they don't count toward <see cref="Max"/>.</summary>
            public readonly Dictionary<string, int> Skipped = new();
            public readonly List<string[]> Lines = new();
            public Timer Timer;
            public bool Running => Stopped == null;
        }

        private sealed class CaptureTarget : NLog.Targets.Target
        {
            protected override void Write(NLog.LogEventInfo e)
            {
                // logconfig.xml sets throwExceptions: never let anything out of here.
                try { CaptureLine(e.FormattedMessage); } catch { }
            }
        }

        // _capLock guards the captures and is the only lock taken on NLog's writing thread.
        // _ruleLock guards the NLog rule; it is never held together with _capLock.
        private static readonly object _capLock = new();
        private static readonly object _ruleLock = new();
        private static readonly Dictionary<string, Capture> _captures = new();
        private static NLog.Config.LoggingConfiguration _ruleConfig;
        private static NLog.Config.LoggingRule _rule;
        private static CaptureTarget _target;
        private static Timer _ruleTimer;

        // ---- capture ops ----

        private static object CaptureStart(Request req)
        {
            string name = OptStringArg(req, "name"), account = OptStringArg(req, "account");
            if ((name == null) == (account == null))
                throw new OpError("bad_request", "give args.name (an online player) or args.account (an account name)");
            int seconds = RangeArg(req, "seconds", 60, 1, 900);
            int max = RangeArg(req, "max", 5000, 1, 20000);
            // notify=false is for headless test clients, with nobody to read the notice; the audit line shows it.
            bool notify = BoolArg(req, "notify", true);
            HashSet<string> include = OpcodeListArg(req, "include"), exclude = OpcodeListArg(req, "exclude");

            if (name != null)
            {
                GamePlayer p = OnlinePlayer(req);
                account = p.Client?.Account?.Name ?? throw new OpError("failed", name + " has no account");
            }
            else
            {
                // Need not be logged in: a capture started first records the login itself.
                DbAccount a = GameServer.Database.FindObjectByKey<DbAccount>(account)
                    ?? throw new OpError("not_found", "no account " + account);
                account = a.Name;
            }

            Capture c;
            lock (_capLock)
            {
                PruneCaptures();
                if (_captures.Values.Count(x => x.Running) >= MaxRunningCaptures)
                    throw new OpError("busy", MaxRunningCaptures + " captures are already running");
                if (_captures.Count >= MaxStoredCaptures)
                {
                    Capture oldest = _captures.Values.Where(x => !x.Running).OrderBy(x => x.Started).FirstOrDefault()
                        ?? throw new OpError("busy", MaxStoredCaptures + " captures are stored and none has finished");
                    _captures.Remove(oldest.Id);
                }

                DateTime now = DateTime.UtcNow;
                c = new Capture
                {
                    Id = NewCaptureId(), Account = account, CreatedBy = req.Actor ?? "unknown",
                    Started = now, Ends = now.AddSeconds(seconds), Max = max, Notify = notify,
                    Include = include, Exclude = exclude,
                };
                _captures[c.Id] = c;
            }

            if (!AddRule())
            {
                lock (_capLock) _captures.Remove(c.Id);
                throw new OpError("failed", "NLog didn't enable Trace on " + TraceLogger + "; nothing is captured");
            }
            Capture started = c;
            c.Timer = new Timer(_ => FinishCapture(started, "time"), null, seconds * 1000, Timeout.Infinite);

            // A player in the world is told now; one not yet in it, when they enter (OnGameEntered).
            GamePlayer inWorld = notify ? InWorldByAccount(account) : null;
            Dictionary<string, object> info;
            lock (_capLock) info = CaptureInfo(c);
            info["noticeSent"] = inWorld != null;
            Audit(req, null, info, info);
            if (inWorld != null) CaptureNotice(c, inWorld, true);
            return info;
        }

        /// <summary>
        /// Lines from <c>from</c> (0-based), at most <c>limit</c>. Optional filters: <c>dir</c> (C&gt;S, S&gt;C, EVT),
        /// <c>opcode</c> (one hex opcode), and <c>include</c> / <c>exclude</c> (opcode lists, as for
        /// <see cref="CaptureStart"/>). Connection events (EVT) pass <c>include</c> and <c>exclude</c>.
        /// </summary>
        private static object CaptureGet(Request req)
        {
            Capture c = CaptureById(req);
            int from = RangeArg(req, "from", 0, 0, int.MaxValue);
            int limit = RangeArg(req, "limit", 500, 1, 5000);
            string dir = OptStringArg(req, "dir");
            if (dir != null && dir != "C>S" && dir != "S>C" && dir != "EVT")
                throw new OpError("invalid", "args.dir must be C>S, S>C or EVT");
            string opcode = OpcodeArg(req)?.ToString("X2", CultureInfo.InvariantCulture);
            HashSet<string> include = OpcodeListArg(req, "include"), exclude = OpcodeListArg(req, "exclude");

            var lines = new List<object>();
            int next;
            Dictionary<string, object> info;
            lock (_capLock)
            {
                int i = from;
                for (; i < c.Lines.Count && lines.Count < limit; i++)
                {
                    string[] l = c.Lines[i];
                    if (dir != null && l[3] != dir) continue;
                    if (opcode != null && l[5] != opcode) continue;
                    if (!Kept(include, exclude, l[3], l[5])) continue;
                    lines.Add(LineInfo(i, l));
                }
                next = i;
                info = CaptureInfo(c);
            }
            info["from"] = from;
            info["next"] = next;
            info["returned"] = lines.Count;

            // Who read whose packets, not what they said.
            Audit(req, null, null, new Dictionary<string, object> { ["id"] = c.Id, ["account"] = c.Account, ["returned"] = lines.Count });
            info["packets"] = lines;
            return info;
        }

        private static object CaptureStop(Request req)
        {
            Capture c = CaptureById(req);
            bool changed = FinishCapture(c, "stopped by " + (req.Actor ?? "unknown"));
            Dictionary<string, object> info;
            lock (_capLock) info = CaptureInfo(c);
            info["changed"] = changed;
            Audit(req, null, null, info);
            return info;
        }

        private static object CaptureList(Request req)
        {
            lock (_capLock)
            {
                PruneCaptures();
                return new Dictionary<string, object>
                {
                    ["traceOn"] = TraceOn(),
                    ["captures"] = _captures.Values.OrderBy(c => c.Started).Select(CaptureInfo).ToList(),
                };
            }
        }

        private static object CaptureDelete(Request req)
        {
            List<Capture> gone;
            lock (_capLock)
            {
                if (BoolArg(req, "all", false))
                    gone = _captures.Values.ToList();
                else
                    gone = new List<Capture> { CaptureById(req) };
            }
            foreach (Capture c in gone) FinishCapture(c, "deleted");
            var deleted = new List<object>();
            lock (_capLock)
                foreach (Capture c in gone)
                {
                    _captures.Remove(c.Id);
                    deleted.Add(CaptureInfo(c));
                }
            var result = new Dictionary<string, object> { ["deleted"] = deleted };
            Audit(req, null, null, result);
            return result;
        }

        // Hex. A number is read as its digits (adminctl.py sends opcode=12 as 12, meaning 0x12).
        private static byte? OpcodeArg(Request req)
        {
            object v = Get(req.Args, "opcode");
            if (v == null) return null;
            return HexByte(v) ?? throw new OpError("invalid", "args.opcode must be a hex byte, such as A1");
        }

        /// <summary>
        /// Reads one hex opcode: a string such as <c>A1</c> or <c>0xA1</c>, or a whole number read as its digits
        /// (adminctl.py sends <c>12</c> as a number, meaning 0x12). Null when it isn't one.
        /// </summary>
        private static byte? HexByte(object v)
        {
            string text = v switch
            {
                double d when d >= 0 && d == Math.Floor(d) => ((long) d).ToString(CultureInfo.InvariantCulture),
                long n when n >= 0 => n.ToString(CultureInfo.InvariantCulture),
                int n when n >= 0 => n.ToString(CultureInfo.InvariantCulture),
                string s => s.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Trim().Substring(2) : s.Trim(),
                _ => null,
            };
            return text != null && byte.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte code)
                ? code : null;
        }

        /// <summary>
        /// Reads an opcode list argument (<c>include</c> or <c>exclude</c>): a comma-separated string or a JSON array.
        /// An entry is a hex opcode for both directions (<c>A1</c>) or one direction (<c>S&gt;C:A1</c>,
        /// <c>C&gt;S:A1</c>); the same byte means a different packet in each direction. Returns the entries as
        /// "dir:XX" keys, or null when the argument is absent or empty.
        /// </summary>
        private static HashSet<string> OpcodeListArg(Request req, string key)
        {
            object v = Get(req.Args, key);
            if (v == null) return null;
            IEnumerable<object> items = v switch
            {
                string s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                List<object> list => list,
                _ => new[] { v },
            };

            var keys = new HashSet<string>();
            foreach (object item in items)
            {
                string text = item as string;
                string dir = null;
                object code = item;
                if (text != null && text.Length > 4 && text[3] == ':')
                {
                    dir = text.Substring(0, 3);
                    code = text.Substring(4);
                }
                byte? b = HexByte(code);
                if (b == null || (dir != null && dir != "C>S" && dir != "S>C"))
                    throw new OpError("invalid", "args." + key + ": " + item +
                        " is not an opcode; use hex such as A1, or S>C:A1 / C>S:A1 for one direction");
                string hex = b.Value.ToString("X2", CultureInfo.InvariantCulture);
                if (dir != "C>S") keys.Add("S>C:" + hex);
                if (dir != "S>C") keys.Add("C>S:" + hex);
            }
            return keys.Count > 0 ? keys : null;
        }

        /// <summary>
        /// Whether a line passes an include and an exclude list (either may be null). Connection events (EVT) always
        /// pass: they show logins, encryption and disconnects, and there are few of them.
        /// </summary>
        private static bool Kept(HashSet<string> include, HashSet<string> exclude, string dir, string opcode)
        {
            if (dir == "EVT" || (include == null && exclude == null)) return true;
            string k = dir + ":" + opcode;
            return (include == null || include.Contains(k)) && (exclude == null || !exclude.Contains(k));
        }

        // ---- capturing ---------------------------------------------------------------------------

        // One PacketTrace line: time, connection, account, direction, transport, opcode, length, body.
        private const string CaptureStartNotice = "Your connection is being logged by staff for diagnostics.";
        private const string CaptureEndNotice = "Diagnostic logging of your connection has ended.";

        // In the middle of the screen and in the system window; every notice is audited.
        private static void CaptureNotice(Capture c, GamePlayer p, bool start)
        {
            string text = start ? CaptureStartNotice : CaptureEndNotice;
            p.Out.SendMessage(text, eChatType.CT_ScreenCenter, eChatLoc.CL_SystemWindow);
            p.Out.SendMessage(text, eChatType.CT_System, eChatLoc.CL_SystemWindow);
            var note = new Dictionary<string, object>
            {
                ["id"] = c.Id, ["account"] = c.Account, ["name"] = p.Name, ["notice"] = start ? "start" : "end",
            };
            Audit(new Request { Actor = c.CreatedBy, Op = "packet.capture.notice", Args = new Dictionary<string, object>() },
                null, null, note);
        }

        // A player entering the world while a capture of their account runs is told again.
        private static void CaptureNoticeOnEnter(GamePlayer p)
        {
            string account = p.Client?.Account?.Name;
            if (account == null) return;
            List<Capture> mine;
            lock (_capLock)
                mine = _captures.Values.Where(c => c.Running && c.Notify &&
                    string.Equals(c.Account, account, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count > 0) CaptureNotice(mine[0], p, true); // one line, however many captures
        }

        private static GamePlayer InWorldByAccount(string account)
        {
            GameClient c = null;
            try { c = ClientService.Instance.GetClientFromAccountName(account); }
            catch (NullReferenceException) { } // a connection that hasn't logged in has no account yet
            GamePlayer p = c?.Player;
            return p != null && p.EnteredGame && p.ObjectState == GameObject.eObjectState.Active ? p : null;
        }

        private static void StopCaptures()
        {
            List<Capture> running;
            lock (_capLock) running = _captures.Values.Where(c => c.Running).ToList();
            foreach (Capture c in running) FinishCapture(c, "server stopping");
            RemoveRule();
        }

        private static void CaptureLine(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            string[] cols = message.Split('\t', 8);
            if (cols.Length < 8) return;

            lock (_capLock)
            {
                DateTime? time = null;
                foreach (Capture c in _captures.Values)
                {
                    if (!string.Equals(cols[2], c.Account, StringComparison.OrdinalIgnoreCase)) continue;
                    time ??= DateTime.TryParseExact(cols[0], "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime t) ? t : DateTime.UtcNow;
                    // Keep what happened inside the window, even if the line arrives a moment later.
                    if (time < c.Started || time > (c.Stopped ?? c.Ends)) continue;
                    if (!Kept(c.Include, c.Exclude, cols[3], cols[5]))
                    {
                        string k = cols[3] + ":" + cols[5];
                        c.Skipped[k] = c.Skipped.TryGetValue(k, out int n) ? n + 1 : 1;
                        c.SkippedTotal++;
                        continue;
                    }
                    if (c.Lines.Count < c.Max) c.Lines.Add(cols);
                    else c.Dropped++;
                }
            }
        }

        private static bool FinishCapture(Capture c, string reason)
        {
            bool changed;
            lock (_capLock)
            {
                changed = c.Running;
                if (changed)
                {
                    DateTime now = DateTime.UtcNow;
                    c.Stopped = now < c.Ends ? now : c.Ends;
                    c.StopReason = reason;
                }
                c.Timer?.Dispose();
                c.Timer = null;
                // Timers and NLog call this off the game loop: the end notice goes out on it.
                if (changed && c.Notify && !_stopping)
                    Enqueue(new Job(() =>
                    {
                        GamePlayer p = InWorldByAccount(c.Account);
                        if (p != null) CaptureNotice(c, p, false);
                        return null;
                    }));
                if (_captures.Values.Any(x => x.Running)) return changed;
            }
            // None runs: drop the rule once late lines have arrived (unless a new capture starts first).
            lock (_ruleLock)
            {
                _ruleTimer?.Dispose();
                _ruleTimer = new Timer(_ =>
                {
                    bool any;
                    lock (_capLock) any = _captures.Values.Any(x => x.Running);
                    if (!any) RemoveRule();
                }, null, (int) CaptureGrace.TotalMilliseconds, Timeout.Infinite);
            }
            return changed;
        }

        private static bool AddRule()
        {
            lock (_ruleLock)
            {
                _ruleTimer?.Dispose();
                _ruleTimer = null;
                NLog.Config.LoggingConfiguration config = NLog.LogManager.Configuration;
                if (config == null) return false;
                // A reloaded logconfig.xml drops our rule: add it again to the configuration in use.
                if (_rule == null || !ReferenceEquals(config, _ruleConfig) || !config.LoggingRules.Contains(_rule))
                {
                    _target ??= new CaptureTarget { Name = "admin-host-capture" };
                    _rule = new NLog.Config.LoggingRule(TraceLogger, NLog.LogLevel.Trace, NLog.LogLevel.Trace, _target);
                    config.LoggingRules.Insert(0, _rule);
                    _ruleConfig = config;
                    NLog.LogManager.ReconfigExistingLoggers();
                }
                return TraceOn();
            }
        }

        private static void RemoveRule()
        {
            lock (_ruleLock)
            {
                if (_rule == null) return;
                try
                {
                    _ruleConfig?.LoggingRules.Remove(_rule);
                    NLog.LogManager.ReconfigExistingLoggers();
                }
                catch (Exception ex) { log.Error("AdminHost could not remove the packet capture rule", ex); }
                _rule = null;
                _ruleConfig = null;
            }
        }

        private static bool TraceOn() => NLog.LogManager.GetLogger(TraceLogger).IsTraceEnabled;

        // ---- helpers -----------------------------------------------------------------------------

        private static void PruneCaptures()
        {
            DateTime cutoff = DateTime.UtcNow - CaptureKeep;
            foreach (Capture c in _captures.Values.Where(x => !x.Running && x.Stopped < cutoff).ToList())
                _captures.Remove(c.Id);
        }

        private static Capture CaptureById(Request req, string key = "id")
        {
            string id = StringArg(req, key);
            lock (_capLock)
                return _captures.TryGetValue(id, out Capture c) ? c : throw new OpError("not_found", "no capture " + id);
        }

        private static string NewCaptureId()
        {
            string id;
            do id = "c-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            while (_captures.ContainsKey(id));
            return id;
        }

        private static Dictionary<string, object> CaptureInfo(Capture c) => new()
        {
            ["id"] = c.Id,
            ["account"] = c.Account,
            ["createdBy"] = c.CreatedBy,
            ["started"] = c.Started.ToString("o"),
            ["ends"] = c.Ends.ToString("o"),
            ["running"] = c.Running,
            ["stopped"] = c.Stopped?.ToString("o"),
            ["stopReason"] = c.StopReason,
            ["lines"] = c.Lines.Count,
            ["max"] = c.Max,
            ["dropped"] = c.Dropped,
            ["include"] = c.Include?.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            ["exclude"] = c.Exclude?.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            ["skipped"] = c.SkippedTotal,
            // Biggest first, with Core's name, so the gaps in the capture are plain.
            ["skippedByOpcode"] = c.Skipped.OrderByDescending(e => e.Value).Select(e => new Dictionary<string, object>
            {
                ["dir"] = e.Key.Substring(0, 3), ["opcode"] = e.Key.Substring(4),
                ["name"] = OpcodeName(e.Key.Substring(0, 3), e.Key.Substring(4)), ["count"] = e.Value,
            }).ToList(),
            ["notify"] = c.Notify,
        };

        private static Dictionary<string, object> LineInfo(int n, string[] l) => new()
        {
            ["n"] = n,
            ["time"] = l[0],
            ["connection"] = l[1],
            ["dir"] = l[3],
            ["transport"] = l[4],
            ["opcode"] = l[5],
            ["name"] = OpcodeName(l[3], l[5]),
            ["length"] = int.TryParse(l[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int len) ? len : -1,
            ["body"] = l[7],
        };

        private static Dictionary<byte, string> _serverNames, _clientNames;

        // Core's own names (eServerPackets, eClientPackets); the first name wins where an opcode has two.
        private static string OpcodeName(string dir, string opcode)
        {
            if (!byte.TryParse(opcode, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte code)) return null;
            Dictionary<byte, string> names = dir switch
            {
                "S>C" => _serverNames ??= Names<eServerPackets>(),
                "C>S" => _clientNames ??= Names<eClientPackets>(),
                _ => null,
            };
            return names != null && names.TryGetValue(code, out string name) ? name : null;
        }

        private static Dictionary<byte, string> Names<T>() where T : struct, Enum
        {
            var d = new Dictionary<byte, string>();
            foreach (string n in Enum.GetNames(typeof(T)))
                d.TryAdd(Convert.ToByte(Enum.Parse(typeof(T), n), CultureInfo.InvariantCulture), n);
            return d;
        }

        // ---- minimal JSON ------------------------------------------------------------------------
        // Objects -> Dictionary<string, object>, arrays -> List<object>, numbers -> double,
        // plus string, bool and null. Enough for requests; strict about syntax.

        private static class Json
        {
            public static object Parse(string text)
            {
                int i = 0;
                object v = Value(text, ref i);
                Ws(text, ref i);
                if (i != text.Length) throw new FormatException("trailing characters at " + i);
                return v;
            }

            private static void Ws(string s, ref int i)
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
            }

            private static object Value(string s, ref int i)
            {
                Ws(s, ref i);
                if (i >= s.Length) throw new FormatException("unexpected end");
                char c = s[i];
                if (c == '{') return Obj(s, ref i);
                if (c == '[') return Arr(s, ref i);
                if (c == '"') return Str(s, ref i);
                if (Lit(s, ref i, "true")) return true;
                if (Lit(s, ref i, "false")) return false;
                if (Lit(s, ref i, "null")) return null;
                return Num(s, ref i);
            }

            private static bool Lit(string s, ref int i, string word)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) return false;
                i += word.Length;
                return true;
            }

            private static Dictionary<string, object> Obj(string s, ref int i)
            {
                var d = new Dictionary<string, object>();
                i++; // {
                Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new FormatException("expected a key at " + i);
                    string key = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new FormatException("expected ':' at " + i);
                    i++;
                    d[key] = Value(s, ref i);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return d; }
                    throw new FormatException("expected ',' or '}' at " + i);
                }
            }

            private static List<object> Arr(string s, ref int i)
            {
                var l = new List<object>();
                i++; // [
                Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return l; }
                    throw new FormatException("expected ',' or ']' at " + i);
                }
            }

            private static string Str(string s, ref int i)
            {
                var sb = new StringBuilder();
                i++; // opening quote
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw new FormatException("control character in string at " + (i - 1));
                    if (c != '\\') { sb.Append(c); continue; }
                    if (i >= s.Length) break;
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length ||
                                !int.TryParse(s.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp))
                                throw new FormatException("bad \\u escape at " + i);
                            sb.Append((char) cp);
                            i += 4;
                            break;
                        default: throw new FormatException("bad escape \\" + e + " at " + (i - 1));
                    }
                }
                throw new FormatException("unterminated string");
            }

            private static double Num(string s, ref int i)
            {
                int start = i;
                if (i < s.Length && s[i] == '-') i++;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] == 'e' || s[i] == 'E' || s[i] == '+' || s[i] == '-'))
                    i++;
                if (i == start || !double.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    throw new FormatException("unexpected character at " + start);
                return d;
            }

            public static string Write(object v)
            {
                var sb = new StringBuilder();
                Write(sb, v);
                return sb.ToString();
            }

            private static void Write(StringBuilder sb, object v)
            {
                switch (v)
                {
                    case null: sb.Append("null"); return;
                    case string s: WriteString(sb, s); return;
                    case bool b: sb.Append(b ? "true" : "false"); return;
                    case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); return;
                    case float f: sb.Append(f.ToString("R", CultureInfo.InvariantCulture)); return;
                    case int or long or short or byte or sbyte or ushort or uint or ulong:
                        sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return;
                    case IDictionary dict:
                        sb.Append('{');
                        bool first = true;
                        foreach (DictionaryEntry e in dict)
                        {
                            if (!first) sb.Append(',');
                            first = false;
                            WriteString(sb, Convert.ToString(e.Key, CultureInfo.InvariantCulture));
                            sb.Append(':');
                            Write(sb, e.Value);
                        }
                        sb.Append('}');
                        return;
                    case IEnumerable list:
                        sb.Append('[');
                        bool firstItem = true;
                        foreach (object item in list)
                        {
                            if (!firstItem) sb.Append(',');
                            firstItem = false;
                            Write(sb, item);
                        }
                        sb.Append(']');
                        return;
                    default: WriteString(sb, Convert.ToString(v, CultureInfo.InvariantCulture)); return;
                }
            }

            private static void WriteString(StringBuilder sb, string s)
            {
                sb.Append('"');
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u").Append(((int) c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
                sb.Append('"');
            }
        }
    }
}
