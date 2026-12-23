using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalFront.Client;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Presentation;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Review follow-up 3B-2 P1: dock visualization and placement blocking
    /// belong exclusively to the 1v1 RTS configuration
    /// (<c>RtsStartingBase</c> + <c>Skirmish1v1</c>). The client decides from
    /// its explicit match configuration — never from the absence (or presence)
    /// of an incoming SupplyDockState packet.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2DockClientConfigTests
    {
        private static readonly EntityId FakeBuilder = new EntityId(777);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);

        private readonly List<GameObject> _created = new List<GameObject>();
        private readonly List<TacticalVerticalSliceRunner> _runners =
            new List<TacticalVerticalSliceRunner>();
        private RemoteSliceSession _session;
        private IBlueprintCatalog _catalog;

        [SetUp]
        public void SetUp()
        {
            _catalog = DefaultBlueprintCatalog.Create();
        }

        [TearDown]
        public void TearDown()
        {
            for (var index = 0; index < _runners.Count; index++)
            {
                if (_runners[index] != null)
                {
                    _runners[index].Shutdown();
                    Object.DestroyImmediate(_runners[index].gameObject);
                }
            }

            _runners.Clear();
            _session?.Dispose();
            _session = null;
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
        }

        [Test]
        public void DedicatedClient_RtsStartingBaseSkirmish1v1_HasDockVisualsAndBlocksPlacement()
        {
            var runner = CreateDedicatedRunner(
                MatchRosterMode.RtsStartingBase, MatchTopologyMode.Skirmish1v1);

            Assert.That(runner.SupplyDockVisualCount, Is.EqualTo(2));
            Assert.That(runner.PlacementController.SupplyDockCount, Is.EqualTo(2));
            Assert.That(GameObject.Find("Supply Dock 0"), Is.Not.Null);
            Assert.That(GameObject.Find("Supply Dock 1"), Is.Not.Null);

            var placement = PlaceBarracksAtCell(runner, new Vector3(-67.8f, 0f, 1.75f));
            Assert.That(placement.Valid, Is.False,
                "1v1 client refuses a building overlapping the supply dock");
            Assert.That(placement.Rejection, Is.EqualTo(PlacementRejection.OverlapsExistingBuilding));
        }

        [Test]
        public void DedicatedClient_RtsStartingBaseTeam2v2_HasNoDocksOrBlocking_EvenWithPacketState()
        {
            var runner = CreateDedicatedRunner(
                MatchRosterMode.RtsStartingBase, MatchTopologyMode.Team2v2);

            // The 2v2 server authoritatively provisions no docks. Prove the
            // client decision is configuration-driven, not packet-absence:
            // even after a valid-looking public state arrives, nothing appears.
            runner.RemoteSession.Bridge.HandleSupplyDockState(
                runner.RemoteSession.Endpoint,
                new SupplyDockStatePayload(SupplyDockStateCodec.Version, 2, 0b01));
            Assert.That(runner.RemoteSession.Bridge.HasSupplyDockState, Is.True);
            runner.StepPresentationFrame(0.016f, 1.0);

            Assert.That(runner.SupplyDockVisualCount, Is.Zero,
                "2v2 RTS client must not build dock visuals");
            Assert.That(runner.PlacementController.SupplyDockCount, Is.Zero,
                "2v2 RTS client must not block dock footprints");
            Assert.That(GameObject.Find("Supply Dock 0"), Is.Null);
            Assert.That(GameObject.Find("Supply Dock 1"), Is.Null);

            var placement = PlaceBarracksAtCell(runner, new Vector3(-67.8f, 0f, 1.75f));
            Assert.That(placement.Valid, Is.True,
                "the same cell is free for placement in 2v2");
            Assert.That(placement.Rejection, Is.EqualTo(PlacementRejection.None));
        }

        [Test]
        public void DedicatedClient_PrototypeArmies_HasNoDocksOrBlocking()
        {
            var runner = CreateDedicatedRunner(
                MatchRosterMode.PrototypeArmies, MatchTopologyMode.Skirmish1v1);

            Assert.That(runner.SupplyDockVisualCount, Is.Zero);
            Assert.That(runner.PlacementController.SupplyDockCount, Is.Zero);
            Assert.That(GameObject.Find("Supply Dock 0"), Is.Null);
            Assert.That(GameObject.Find("Supply Dock 1"), Is.Null);

            var placement = PlaceBarracksAtCell(runner, new Vector3(-67.8f, 0f, 1.75f));
            Assert.That(placement.Valid, Is.True,
                "PrototypeArmies placement is never blocked by docks");
        }

        [Test]
        public void LocalRunner_PrototypeArmies_AlsoHasNoDocksOrBlocking()
        {
            var root = Root();
            var runner = root.AddComponent<TacticalVerticalSliceRunner>();
            runner.RosterMode = MatchRosterMode.PrototypeArmies;
            runner.Initialize(4, createVisuals: true, autoStartRealTime: false);
            _runners.Add(runner);

            Assert.That(runner.SupplyDockVisualCount, Is.Zero);
            Assert.That(runner.PlacementController.SupplyDockCount, Is.Zero);
            var placement = PlaceBarracksAtCell(runner, new Vector3(-67.8f, 0f, 1.75f));
            Assert.That(placement.Valid, Is.True);
        }

        private TacticalVerticalSliceRunner CreateDedicatedRunner(
            MatchRosterMode rosterMode, MatchTopologyMode topologyMode)
        {
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var carrier = OwnDatagramCarrier.CreateClient(
                pipe, pipe.CreateEndpoint(), serverAddress, clock);
            _session = new RemoteSliceSession(carrier, clock);

            var root = Root();
            var runner = root.AddComponent<TacticalVerticalSliceRunner>();
            runner.RosterMode = rosterMode;
            // Reflection keeps this regression compiling against the pre-fix
            // 3B-2 snapshot (where the explicit topology seam did not exist),
            // so the 2v2 case fails there on the actual mismatch rather than
            // on a compile error.
            var property = typeof(TacticalVerticalSliceRunner).GetProperty(
                "TopologyMode", BindingFlags.Instance | BindingFlags.Public);
            property?.SetValue(runner, topologyMode);
            runner.InitializeDedicatedClient(_session, createVisuals: true, autoStartRealTime: false);
            _runners.Add(runner);
            runner.StepPresentationFrame(0.016f, 0.0);
            return runner;
        }

        private (bool Valid, PlacementRejection Rejection) PlaceBarracksAtCell(
            TacticalVerticalSliceRunner runner, Vector3 worldPoint)
        {
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            var controller = runner.PlacementController;
            controller.SetProjector(new FixedGroundProjector());
            Assert.That(controller.StartPlacement(FakeBuilder, BarracksBlueprint, definition),
                Is.True);
            runner.InputManager.SetMockMode(true);
            runner.InputManager.SetMockMousePosition(
                new FixedGroundProjector().ScreenForWorld(worldPoint));
            controller.ManualUpdate(1UL, 1_000_000);
            var result = (controller.IsPlacementValid, controller.GeometryRejection);
            controller.CancelPlacement();
            return result;
        }

        private GameObject Root()
        {
            var root = new GameObject("Subpacket3B2DockClientConfigTests_Root_" + _created.Count);
            _created.Add(root);
            return root;
        }

        private sealed class FixedGroundProjector : IUnitPointerProjector
        {
            public Vector2 ScreenSizePixels => new Vector2(800f, 800f);

            public bool TryGetGroundPoint(Vector2 screenPixels, out Vector3 groundWorld)
            {
                groundWorld = new Vector3(
                    screenPixels.x - 400f, UnitPickMath.GroundHeightMetres, screenPixels.y - 400f);
                return true;
            }

            public Vector3 ProjectToScreen(Vector3 world) =>
                new Vector3(world.x + 400f, 0f, world.z + 400f);

            public Vector2 ScreenForWorld(Vector3 world) =>
                new Vector2(world.x + 400f, world.z + 400f);
        }
    }
}
