using System;
using System.Collections.Generic;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using UnityEngine;

namespace GlobalFront.Client
{
    /// <summary>
    /// Interactive entry point of the Step 4.6.5 playtest: the same 402-unit,
    /// Fog-of-War match the synthetic PlayMode test drives, with the camera rig
    /// and the selection driver in the player's hands instead of a bot's.
    ///
    /// The menu item cannot start a match directly — entering Play Mode reloads
    /// the domain and Unity destroys editor-side objects — so it leaves a
    /// <see cref="UnityEditor.SessionState"/> flag behind and the runtime hook
    /// picks it up after the scene loads. The first frame then stands up a
    /// dedicated server on an OS-assigned free port, connects the ordinary
    /// dedicated client to it, and starts the match once the client's handshake
    /// has taken Player 1. Player 2 is held by a server-side session with no
    /// transport binding: the match needs both owners to exist, and the player
    /// should face an army rather than an empty field.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class InteractivePlaytestBootstrap : MonoBehaviour
    {
        /// <summary>Menu path of the interactive playtest.</summary>
        public const string MenuPath = "GlobalFront/Playtest/Launch 400-Unit Dedicated Match";

        /// <summary>Menu path of the playable RTS slice (ТЗ 6.1-D): RtsStartingBase roster,
        /// build/produce/cancel UI live, digits 1..4 as hotkeys.</summary>
        public const string PlayableMenuPath = "GlobalFront/Playtest/Launch Playable RTS Match (1v1 Base & Build)";

        /// <summary>Combatants per side, plus a base each, is the 402-unit roster.</summary>
        public const int UnitsPerPlayer = 200;

        /// <summary>Authoritative tick rate, matching the synthetic playtest.</summary>
        public const int PlaytestTickRate = 20;

        private const string PendingSessionKey = "GlobalFront.InteractivePlaytest.Pending";
        private const string PlayablePendingSessionKey = "GlobalFront.PlayableRts.Pending";
        private const string ServerObjectName = "[GlobalFront Interactive Playtest Server]";
        private const float ClientConnectTimeoutSeconds = 20f;

        private static readonly CombatStats PlaytestCombatStats =
            new CombatStats(UnitCatalog.PrototypeMaximumHealth, damage: 16, rangeMm: 7000, cooldownTicks: 10);

        private DedicatedServerRunner _server;
        private GameObject _serverObject;
        private TacticalVerticalSliceRunner _runner;
        private bool _started;
        private bool _playableRts;
        private float _deadline;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void LaunchIfRequested()
        {
#if UNITY_EDITOR
            // No static "already handled" latch: this project disables the play-mode
            // domain reload (Enter Play Mode Options), so a static field would
            // survive from the PREVIOUS play session and silently skip this one —
            // the exact failure the first live click test hit. Each SessionState
            // flag consumes itself instead, and CreateBootstrap refuses duplicates.
            if (UnityEditor.SessionState.GetBool(PendingSessionKey, false))
            {
                UnityEditor.SessionState.SetBool(PendingSessionKey, false);
                CreateBootstrap(playableRts: false);
                return;
            }

            if (UnityEditor.SessionState.GetBool(PlayablePendingSessionKey, false))
            {
                UnityEditor.SessionState.SetBool(PlayablePendingSessionKey, false);
                CreateBootstrap(playableRts: true);
            }
#endif
        }

#if UNITY_EDITOR
        [UnityEditor.MenuItem(MenuPath)]
        public static void LaunchFromMenu()
        {
            LaunchFromMenuInternal(playableRts: false);
        }

        [UnityEditor.MenuItem(PlayableMenuPath)]
        public static void LaunchPlayableFromMenu()
        {
            LaunchFromMenuInternal(playableRts: true);
        }

        private static void LaunchFromMenuInternal(bool playableRts)
        {
            if (UnityEditor.EditorApplication.isCompiling)
            {
                Debug.LogWarning("[GlobalFront] the playtest cannot start while scripts are compiling.");
                return;
            }

            if (UnityEditor.EditorApplication.isPlaying)
            {
                CreateBootstrap(playableRts);
                return;
            }

            if (UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return;
            }

            UnityEditor.SessionState.SetBool(
                playableRts ? PlayablePendingSessionKey : PendingSessionKey, true);
            UnityEditor.EditorApplication.EnterPlaymode();
        }
#endif

        private static void CreateBootstrap(bool playableRts)
        {
            if (FindAnyObjectByType<InteractivePlaytestBootstrap>() != null)
            {
                Debug.LogWarning("[GlobalFront] an interactive playtest is already running.");
                return;
            }

            var root = new GameObject("[GlobalFront Interactive Playtest]");
            DontDestroyOnLoad(root);
            var bootstrap = root.AddComponent<InteractivePlaytestBootstrap>();
            bootstrap._playableRts = playableRts;
        }

        private void Update()
        {
            if (!_started)
            {
                _started = true;
                StartServerAndClient();
                return;
            }

            if (_runner == null || _runner.RemoteSession == null)
            {
                enabled = false;
                return;
            }

            if (_runner.RemoteSession.IsConnected)
            {
                StartMatch();
                enabled = false;
                return;
            }

            if (Time.realtimeSinceStartup > _deadline)
            {
                Fail($"the dedicated client did not connect within {ClientConnectTimeoutSeconds:0} s.");
            }
        }

        private void StartServerAndClient()
        {
            try
            {
                _serverObject = new GameObject(ServerObjectName);
                DontDestroyOnLoad(_serverObject);
                _server = _serverObject.AddComponent<DedicatedServerRunner>();

                // The playtest bootstrap starts the match explicitly once the client
                // connects and the phantom opponent is assigned, so disable auto-start.
                _server.AutoStartMatch = false;
                if (_playableRts)
                {
                    _server.RosterMode = MatchRosterMode.RtsStartingBase;
                }

                // Port 0 asks the OS for a free port, so a previous playtest or a
                // second editor cannot collide with this one.
                _server.Initialize(0, PlaytestTickRate, maxPlayers: 2);

                if (!(_server.Carrier is LiteNetLibCarrier carrier) || carrier.LocalPort <= 0)
                {
                    Fail("the dedicated server did not bind a UDP port.");
                    return;
                }

                // The roster the server will provision decides how the client's
                // view pool is warmed, so it travels with the activation rather
                // than being set afterwards: the pool is planned during
                // InitializeDedicatedClient, before this call returns.
                _runner = GlobalFrontRuntimeBootstrap.ActivateDedicatedClient(
                    "127.0.0.1",
                    carrier.LocalPort,
                    createVisuals: true,
                    rosterMode: _playableRts
                        ? MatchRosterMode.RtsStartingBase
                        : MatchRosterMode.PrototypeArmies,
                    topologyMode: MatchTopologyMode.Skirmish1v1);

                if (_playableRts)
                {
                    // Safety net for the build/produce loop (ТЗ 6.1-D). The warm-up
                    // sizes the pool for the starting base plus a per-archetype
                    // floor, and this is the playtest harness, not a ranked match:
                    // a player who raises more buildings than the floor allows
                    // should get one grown block, not an invisible building. OD-26
                    // stays intact where it matters — the 402-unit match and every
                    // shipped client path keep growth off.
                    _runner.ViewPool.AllowCombatGrowth = true;
                }
                _deadline = Time.realtimeSinceStartup + ClientConnectTimeoutSeconds;
                Debug.Log($"[GlobalFront] playtest server listening on UDP {carrier.LocalPort}; connecting the local client...");
            }
            catch (Exception exception)
            {
                Fail(exception.Message);
            }
        }

        private void StartMatch()
        {
            try
            {
                var host = _server != null ? _server.Host : null;
                if (host == null)
                {
                    Fail("the server host disappeared before the match could start.");
                    return;
                }

                var local = _runner.LocalPlayer;
                if (!local.IsValid)
                {
                    Fail("the client has not been assigned a player yet.");
                    return;
                }

                // A second owner for the match roster. It never connects a
                // transport, so its army holds its spawn until the player finds it.
                var opponentSession = host.CreateSession(host.CreateConnectionHandle());
                if (host.TryJoinMatch(opponentSession, _server.Match, out var opponent) != JoinResult.Assigned)
                {
                    Fail("the server refused the opponent session.");
                    return;
                }

                _runner.CameraController.EnableEdgePan = true;

                if (_playableRts)
                {
                    // The phantom session never travels the transport handshake, so
                    // the server's own TryStartMatchWhenReady (keyed on handshakes)
                    // still sees one player — the RTS roster must start manually,
                    // exactly like the 402-unit path above, just with the starting
                    // base config: faction HQ, builder, $10,000 per side.
                    var rtsOwners = new[] { local, opponent };
                    // Audit 8dabda4 finding 05: this path starts the match
                    // manually (AutoStartMatch is off), so it must install the
                    // PlayerId-keyed faction map itself — a factions:null RTS
                    // lobby provisions USA rows, and the simulation must gate
                    // by those same factions before the first tick.
                    host.SetPlayerFactions(
                        DedicatedServerRunner.BuildFactionsByPlayerId(rtsOwners, slotFactions: null));
                    if (!host.TryStartSessionMatch(
                            _server.Match,
                            DedicatedServerRunner.BuildRtsStartingRoster(
                                rtsOwners, factions: null, MatchTopologyMode.Skirmish1v1),
                            out _))
                    {
                        Fail("the server refused the RTS starting-base match.");
                        return;
                    }

                    // The camera opens on the local HQ: skirmish slot 0 sits at
                    // (−60 000 mm, 0).
                    _runner.CameraController.SetFocusPoint(new Vector3(-60f, 0f, 0f), immediate: true);
                    _runner.CameraController.SetHeight(90f, immediate: true);
                    _runner.CameraController.SnapToTarget();

                    Debug.Log(
                        "[GlobalFront] playable RTS match running: HQ + builder + $10,000. " +
                        "Select the builder for the build menu (or digits 1..4), right-click to move; " +
                        "the opponent's base mirrors yours to the east.");
                    return;
                }

                if (!host.TryStartSessionMatch(_server.Match, BuildMatchConfig(local, opponent), out _))
                {
                    Fail("the server refused the 402-unit match.");
                    return;
                }

                _runner.CameraController.SetFocusPoint(new Vector3(-45f, 0f, 0f), immediate: true);
                _runner.CameraController.SetHeight(90f, immediate: true);
                _runner.CameraController.SnapToTarget();

                Debug.Log(
                    "[GlobalFront] 402-unit match running. Left-drag to box-select, right-click to move or attack; " +
                    "the enemy is hidden by Fog of War until your units make contact.");
            }
            catch (Exception exception)
            {
                Fail(exception.Message);
            }
        }

        private void Fail(string message)
        {
            Debug.LogError("[GlobalFront] interactive playtest: " + message);
            enabled = false;
            Shutdown();
        }

        private void OnDestroy() => Shutdown();

        private void Shutdown()
        {
            if (_server != null)
            {
                _server.Shutdown();
                _server = null;
            }

            if (_serverObject != null)
            {
                Destroy(_serverObject);
                _serverObject = null;
            }
        }

        private static MatchConfig BuildMatchConfig(PlayerId local, PlayerId opponent)
        {
            var units = new List<UnitSpawnSpec>(UnitsPerPlayer * 2 + 2);
            AddArmy(units, local, frontStartX: -25_000, rearStartX: -65_000);
            AddArmy(units, opponent, frontStartX: 25_000, rearStartX: 65_000);
            units.Add(new UnitSpawnSpec(
                local, new WorldPointMm(-90_000, 0), 1, false, UnitKinds.BaseStructure));
            units.Add(new UnitSpawnSpec(
                opponent, new WorldPointMm(90_000, 0), 1, false, UnitKinds.BaseStructure));
            return new MatchConfig(PlaytestCombatStats, units.ToArray());
        }

        private static void AddArmy(
            List<UnitSpawnSpec> units,
            PlayerId owner,
            int frontStartX,
            int rearStartX)
        {
            for (var block = 0; block < 2; block++)
            {
                var startX = block == 0 ? frontStartX : rearStartX;
                for (var index = 0; index < 100; index++)
                {
                    var column = index % 10;
                    var row = index / 10;
                    var kind = (index & 1) == 0 ? UnitKinds.Scout : UnitKinds.Tank;
                    units.Add(new UnitSpawnSpec(
                        owner,
                        new WorldPointMm(startX + column * 2_000, -9_000 + row * 2_000),
                        350,
                        true,
                        kind));
                }
            }
        }
    }
}
