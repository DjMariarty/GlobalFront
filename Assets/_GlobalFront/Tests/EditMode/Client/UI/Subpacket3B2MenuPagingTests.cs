using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using UnityEngine.UI;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.UI
{
    /// <summary>
    /// Audit finding 10 (P1): paged production/build menus, zero-GC page
    /// switching, real per-entry display names and costs, hotkeys 1–4/1–6 on
    /// the current page, page reset rules, incomplete last-page guards and
    /// HUD click containment through the real input path.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2MenuPagingTests
    {
        private static readonly PlayerId LocalPlayer = new PlayerId(1);
        private static readonly BlueprintId HqBlueprint = new BlueprintId(110);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId FactoryBlueprint = new BlueprintId(114);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);

        private readonly List<GameObject> _created = new List<GameObject>();

        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitViewTickBuffer _tickBuffer;
        private UnitViewBinder _binder;
        private int _tick;
        private UnitSelectionController _selection;
        private RtsInputManager _input;
        private FixedGroundProjector _projector;
        private TacticalHudPointerBlocker _blocker;
        private RecordingSink _sink;
        private IBlueprintCatalog _catalog;
        private BuildingPlacementController _controller;
        private ProductionMenuPresenter _productionMenu;
        private BuildMenuPresenter _buildMenu;
        private int _selectedCounter = 100;

        [SetUp]
        public void SetUp()
        {
            _pool = new UnitViewPool(Root().transform);
            _world = new ClientReplicationWorld(64);
            _tickBuffer = new UnitViewTickBuffer(64, 1, UnitCatalog.Default);
            _binder = new UnitViewBinder(_pool, _world, _tickBuffer);
            _selection = new UnitSelectionController(_binder, _world, LocalPlayer);
            _input = AddComponent<RtsInputManager>("Input");
            _input.SetMockMode(true);
            _blocker = new TacticalHudPointerBlocker(capacity: 8);
            _projector = new FixedGroundProjector();
            _sink = new RecordingSink();
            _catalog = DefaultBlueprintCatalog.Create();
            _controller = new BuildingPlacementController(
                _world, _catalog, _input, _blocker, _selection, _sink);
            _controller.SetProjector(_projector);

            var productionGo = AddComponent<ProductionMenuPresenter>("Production Menu");
            Assert.That(productionGo.Build(), Is.True);
            productionGo.Configure(_catalog, _selection, _sink);
            productionGo.RegisterBlockingRects(_blocker);
            _productionMenu = productionGo;

            var buildGo = AddComponent<BuildMenuPresenter>("Build Menu");
            Assert.That(buildGo.Build(), Is.True);
            buildGo.Configure(_catalog, _controller);
            buildGo.RegisterBlockingRects(_blocker);
            _buildMenu = buildGo;
        }

        [TearDown]
        public void TearDown()
        {
            _pool?.Dispose();
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
            _pool = null;
            _world = null;
            _tickBuffer = null;
            _binder = null;
            _selection = null;
            _input = null;
            _blocker = null;
            _sink = null;
            _catalog = null;
            _controller = null;
            _productionMenu = null;
            _buildMenu = null;
        }

        [Test]
        public void ProductionPaging_AllFiveFactions_EveryPageEntryNamedAndRuleValid()
        {
            var seenNames = new Dictionary<ushort, string>();
            for (var factionIndex = 0; factionIndex < 5; factionIndex++)
            {
                var faction = FactionForIndex(factionIndex);
                var producers = new[]
                {
                    FactionRosterCompletenessValidator.GetHqBlueprintId(faction),
                    BarracksForFaction(faction),
                    FactoryForFaction(faction),
                };

                foreach (var producerId in producers)
                {
                    Assert.That(_catalog.TryGet(producerId, out var producer), Is.True);
                    var entity = new EntityId((ulong)++_selectedCounter);
                    _productionMenu.Sync(
                        true, entity, producer.Id, OwnedBuildingStatus.Operational,
                        progressMilli: 0, credits: 1_000_000,
                        hasDigest: false, digest: default);

                    Assert.That(_productionMenu.IsVisible, Is.True,
                        $"producer {producerId} must show the production menu");
                    Assert.That(_productionMenu.TotalEntryCount, Is.GreaterThan(0));
                    var expectedPages =
                        (_productionMenu.TotalEntryCount + ProductionMenuPresenter.MaxButtons - 1) /
                        ProductionMenuPresenter.MaxButtons;
                    Assert.That(_productionMenu.PageCount, Is.EqualTo(expectedPages),
                        $"producer {producerId} page count");
                    Assert.That(_productionMenu.PageIndicator.text,
                        Is.EqualTo("1/" + expectedPages));

                    for (var page = 0; page < expectedPages; page++)
                    {
                        if (page > 0)
                        {
                            Assert.That(_productionMenu.NextPageButton.interactable, Is.True);
                            _productionMenu.NextPageButton.onClick.Invoke();
                        }

                        Assert.That(_productionMenu.CurrentPage, Is.EqualTo(page));
                        Assert.That(_productionMenu.PageIndicator.text,
                            Is.EqualTo((page + 1) + "/" + expectedPages));

                        for (var slot = 0; slot < ProductionMenuPresenter.MaxButtons; slot++)
                        {
                            var visible = _productionMenu.GetVisibleEntry(slot);
                            var absoluteIndex = page * ProductionMenuPresenter.MaxButtons + slot;
                            if (absoluteIndex >= _productionMenu.TotalEntryCount)
                            {
                                Assert.That(visible.Id.IsValid, Is.False,
                                    "an empty slot exposes no blueprint");
                                Assert.That(_productionMenu.GetUnitButton(slot).gameObject.activeSelf,
                                    Is.False, "empty slots are inactive");
                                continue;
                            }

                            var expected = _productionMenu.GetEntry(absoluteIndex);
                            Assert.That(visible.Id, Is.EqualTo(expected.Id),
                                $"page {page} slot {slot} is entry {absoluteIndex}");
                            Assert.That(
                                ProductionRules.CanProduceBlueprint(
                                    producer, visible, producer.Faction),
                                Is.True,
                                $"every menu entry passes the production rule ({producerId}→{visible.Id.Value})");

                            var label = _productionMenu.GetUnitLabel(slot).text;
                            var expectedLabel =
                                ProductionText.DisplayNameFor(visible) + "\n$" + visible.Cost;
                            Assert.That(label, Is.EqualTo(expectedLabel),
                                "label matches cached name and price");
                            Assert.That(label, Does.Contain("$"));
                            var name = label.Substring(0, label.IndexOf('\n'));
                            Assert.That(name, Is.Not.EqualTo("Vehicle"));
                            Assert.That(name, Is.Not.EqualTo("Infantry"));
                            Assert.That(name, Is.Not.EqualTo("Unit"));
                            Assert.That(name, Is.Not.EqualTo("Building"));
                            seenNames[visible.Id.Value] = name;
                            Assert.That(_productionMenu.GetUnitButton(slot).interactable, Is.True);
                        }
                    }

                    Assert.That(_productionMenu.PreviousPageButton.GetComponent<Image>().raycastTarget,
                        Is.True);
                    Assert.That(_productionMenu.NextPageButton.GetComponent<Image>().raycastTarget,
                        Is.True);
                }
            }

            // Required USA key roster reachability through pages.
            Assert.That(seenNames[109], Is.EqualTo("Chinook"),
                "War Factory page 2 contains Chinook");
            Assert.That(seenNames[174], Is.EqualTo("Dozer"));
            Assert.That(seenNames[224], Is.EqualTo("Dozer"));
            Assert.That(seenNames[222], Is.EqualTo("Supply Truck"));
            Assert.That(seenNames[373], Is.EqualTo("Worker"));
            Assert.That(seenNames[323], Is.EqualTo("Scrap Truck"));
            Assert.That(seenNames[424], Is.EqualTo("IMR Medvezh"));
            Assert.That(seenNames[434], Is.EqualTo("КЗКТ-74281"));
            Assert.That(seenNames[524], Is.EqualTo("CEV Kodiak"));
            Assert.That(seenNames[534], Is.EqualTo("Heavy Hauler"));
        }

        [Test]
        public void ProductionPaging_PageSurvivesSameProducerUpdates_ResetsOnEntityOrBlueprintChange()
        {
            var factoryEntity = new EntityId(500);
            _productionMenu.Sync(
                true, factoryEntity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);
            Assert.That(_productionMenu.PageCount, Is.EqualTo(2));
            _productionMenu.NextPageButton.onClick.Invoke();
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));

            // Same EntityId: a credit change and a queue update keep the page.
            _productionMenu.Sync(
                true, factoryEntity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 9_000,
                hasDigest: true,
                digest: new PlayerQueueDigestEntry(500, 1, 101, 10));
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1),
                "balance/queue updates for the same producer keep the page");

            // A different EntityId with the same BlueprintId resets to page 0.
            _productionMenu.Sync(
                true, new EntityId(501), FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 9_000,
                hasDigest: false, digest: default);
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(0),
                "switching to another factory entity resets the page");

            _productionMenu.NextPageButton.onClick.Invoke();
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));
            _productionMenu.Sync(
                true, new EntityId(501), HqBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 9_000,
                hasDigest: false, digest: default);
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(0),
                "switching to another producer blueprint resets the page");
            Assert.That(_productionMenu.PageIndicator.text, Is.EqualTo("1/1"));
            Assert.That(_productionMenu.PreviousPageButton.gameObject.activeSelf, Is.False);
            Assert.That(_productionMenu.NextPageButton.gameObject.activeSelf, Is.False,
                "single-page producer hides/disables both page controls");
        }

        [Test]
        public void ProductionPaging_CurrentPageHotkeysAndClicksSendExactBlueprint_LastPageGuardsEmptySlots()
        {
            var entity = new EntityId(600);
            _productionMenu.RequestedTick = 77;
            _productionMenu.Sync(
                true, entity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);

            var entryPage0Slot0 = _productionMenu.GetVisibleEntry(0).Id;
            Assert.That(_productionMenu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_sink.Commands[^1].Blueprint, Is.EqualTo(entryPage0Slot0),
                "page 0 hotkey slot 0 sends the first visible blueprint");

            _productionMenu.NextPageButton.onClick.Invoke();
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));
            var entryPage1Slot0 = _productionMenu.GetVisibleEntry(0).Id;
            Assert.That(entryPage1Slot0, Is.Not.EqualTo(entryPage0Slot0),
                "page 2 slot 0 is a different entry");
            Assert.That(_productionMenu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_sink.Commands[^1].Blueprint, Is.EqualTo(entryPage1Slot0),
                "hotkey 1 on page 2 maps to the second page's first entry");

            _productionMenu.GetUnitButton(1).onClick.Invoke();
            Assert.That(_sink.Commands[^1].Blueprint,
                Is.EqualTo(_productionMenu.GetVisibleEntry(1).Id),
                "a click on page 2 sends that button's exact BlueprintId");

            // USA War Factory has 7 entries → page 2 has 3 active and slot 4
            // (index 3) is empty. Neither mouse nor hotkey may order it.
            var before = _sink.Commands.Count;
            Assert.That(_productionMenu.GetVisibleEntry(3).Id.IsValid, Is.False);
            Assert.That(_productionMenu.GetUnitButton(3).gameObject.activeSelf, Is.False);
            Assert.That(_productionMenu.TryOrderUnitBySlot(3), Is.False,
                "hotkey for an empty last-page slot is refused");
            _productionMenu.GetUnitButton(3).onClick.Invoke();
            Assert.That(_sink.Commands.Count, Is.EqualTo(before),
                "neither mouse path nor hotkey emits an order for an empty slot");
        }

        [Test]
        public void ProductionPaging_SwitchPagesAfterWarmup_IsZeroGC()
        {
            _productionMenu.Sync(
                true, new EntityId(700), FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);

            // Warm up both pages once (labels, indicator strings, SetActive) and
            // exercise the exact click path the hot key/page buttons use.
            _productionMenu.NextPageButton.onClick.Invoke();
            _productionMenu.PreviousPageButton.onClick.Invoke();
            _productionMenu.NextPage();
            _productionMenu.PreviousPage();
            _productionMenu.NextPageButton.onClick.Invoke();
            _productionMenu.PreviousPageButton.onClick.Invoke();

            Assert.That(
                () =>
                {
                    _productionMenu.NextPageButton.onClick.Invoke();
                    _productionMenu.PreviousPageButton.onClick.Invoke();
                    _productionMenu.NextPage();
                    _productionMenu.PreviousPage();
                },
                GcAssert.Not.AllocatingGCMemory(),
                "audit finding 10: page switching must not allocate after warm-up");
        }

        [Test]
        public void BuildPaging_AllFiveFactions_NamesReachEveryBuilding_AndDropZoneReachable()
        {
            var seen = new Dictionary<ushort, string>();
            for (var factionIndex = 0; factionIndex < 5; factionIndex++)
            {
                var faction = FactionForIndex(factionIndex);
                var builderEntity = new EntityId((ulong)(++_selectedCounter));
                _buildMenu.Sync(true, builderEntity, faction, credits: 1_000_000);
                Assert.That(_buildMenu.IsVisible, Is.True);
                Assert.That(_buildMenu.TotalEntryCount, Is.GreaterThan(0));
                var expectedPages =
                    (_buildMenu.TotalEntryCount + BuildMenuPresenter.MaxButtons - 1) /
                    BuildMenuPresenter.MaxButtons;
                Assert.That(_buildMenu.PageCount, Is.EqualTo(expectedPages));
                Assert.That(_buildMenu.PageIndicator.text, Is.EqualTo("1/" + expectedPages));

                for (var page = 0; page < expectedPages; page++)
                {
                    if (page > 0)
                    {
                        _buildMenu.NextPageButton.onClick.Invoke();
                    }

                    Assert.That(_buildMenu.CurrentPage, Is.EqualTo(page));
                    Assert.That(_buildMenu.PageIndicator.text,
                        Is.EqualTo((page + 1) + "/" + expectedPages));
                    for (var slot = 0; slot < BuildMenuPresenter.MaxButtons; slot++)
                    {
                        var visible = _buildMenu.GetVisibleEntry(slot);
                        var absoluteIndex = page * BuildMenuPresenter.MaxButtons + slot;
                        if (absoluteIndex >= _buildMenu.TotalEntryCount)
                        {
                            Assert.That(visible.Id.IsValid, Is.False);
                            Assert.That(_buildMenu.GetSlotButton(slot).gameObject.activeSelf, Is.False);
                            Assert.That(_buildMenu.TryStartPlacementBySlot(slot), Is.False);
                            continue;
                        }

                        var expected = _buildMenu.GetEntry(absoluteIndex);
                        Assert.That(visible.Id, Is.EqualTo(expected.Id));
                        var label = _buildMenu.GetSlotLabel(slot).text;
                        Assert.That(label,
                            Is.EqualTo(BuildingPlacementText.DisplayNameFor(visible) +
                                       "\n$" + visible.Cost));
                        var name = label.Substring(0, label.IndexOf('\n'));
                        Assert.That(name, Is.Not.EqualTo("Building"));
                        seen[visible.Id.Value] = name;
                        Assert.That(_buildMenu.GetSlotButton(slot).interactable, Is.True);
                    }
                }

                Assert.That(_buildMenu.PreviousPageButton.GetComponent<Image>().raycastTarget,
                    Is.True);
                Assert.That(_buildMenu.NextPageButton.GetComponent<Image>().raycastTarget,
                    Is.True);
            }

            // USA key roster, including Drop Zone 160 and Airfield 115 as a
            // structure (aviation production stays disabled).
            Assert.That(seen.ContainsKey(112), Is.True);
            Assert.That(seen.ContainsKey(110), Is.True);
            Assert.That(seen.ContainsKey(111), Is.True);
            Assert.That(seen.ContainsKey(113), Is.True);
            Assert.That(seen.ContainsKey(114), Is.True);
            Assert.That(seen.ContainsKey(115), Is.True);
            Assert.That(seen.ContainsKey(160), Is.True);
            Assert.That(seen.ContainsKey(116), Is.True);
            Assert.That(seen.ContainsKey(117), Is.True);
            Assert.That(seen.ContainsKey(118), Is.True);
            Assert.That(seen[160], Is.EqualTo("Drop Zone"));

            // Missing China/GLA/Russia/NATO labels are now named as well.
            Assert.That(seen[217], Is.Not.EqualTo("Building"));
            Assert.That(seen[226], Is.EqualTo("Nuclear Missile"));
            Assert.That(seen[318], Is.EqualTo("Scud Storm"));
            Assert.That(seen[419], Is.EqualTo("Bastion"));
            Assert.That(seen[521], Is.EqualTo("Kinetic Strike"));
        }

        [Test]
        public void BuildPaging_ButtonsStartExactPlacement_LastPageEmptySlotsBlocked()
        {
            var builder = new EntityId(800);
            _buildMenu.Sync(true, builder, FactionId.USA, credits: 1_000_000);
            Assert.That(_buildMenu.PageCount, Is.EqualTo(2));
            _buildMenu.NextPageButton.onClick.Invoke();
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(1));
            Assert.That(_buildMenu.VisibleSlotCount, Is.EqualTo(4),
                "USA has 10 buildable rows: 6 on page 1, 4 on page 2");

            for (var slot = 0; slot < _buildMenu.VisibleSlotCount; slot++)
            {
                var entry = _buildMenu.GetVisibleEntry(slot);
                Assert.That(_buildMenu.GetSlotButton(slot).interactable, Is.True);
                _buildMenu.GetSlotButton(slot).onClick.Invoke();
                Assert.That(_controller.IsPlacing, Is.True, $"slot {slot} starts placement");
                Assert.That(_controller.ActiveBlueprint, Is.EqualTo(entry.Id));
                _controller.CancelPlacement();
                _buildMenu.Sync(true, builder, FactionId.USA, credits: 1_000_000);
            }

            for (var slot = _buildMenu.VisibleSlotCount; slot < BuildMenuPresenter.MaxButtons; slot++)
            {
                Assert.That(_buildMenu.GetSlotButton(slot).gameObject.activeSelf, Is.False);
                Assert.That(_buildMenu.TryStartPlacementBySlot(slot), Is.False);
                _buildMenu.GetSlotButton(slot).onClick.Invoke();
                Assert.That(_controller.IsPlacing, Is.False,
                    "an empty last-page slot must not start placement");
            }
        }

        [Test]
        public void BuildPaging_ResetsOnBuilderEntityOrFactionChange_PreservesOnCreditUpdate_ZeroGC()
        {
            var builder = new EntityId(900);
            _buildMenu.Sync(true, builder, FactionId.GLA, credits: 1_000_000);
            Assert.That(_buildMenu.PageCount, Is.EqualTo(2));
            _buildMenu.NextPageButton.onClick.Invoke();
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(1));

            _buildMenu.Sync(true, builder, FactionId.GLA, credits: 5_000);
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(1),
                "credit updates for the same builder keep the page");

            _buildMenu.Sync(true, new EntityId(901), FactionId.GLA, credits: 5_000);
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(0),
                "a different builder EntityId resets the page");
            Assert.That(_buildMenu.PreviousPageButton.gameObject.activeSelf, Is.True);
            Assert.That(_buildMenu.NextPageButton.gameObject.activeSelf, Is.True);
            _buildMenu.PreviousPageButton.onClick.Invoke();
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(0),
                "previous on page 0 is a guarded no-op");

            _buildMenu.NextPageButton.onClick.Invoke();
            _buildMenu.Sync(true, new EntityId(901), FactionId.USA, credits: 5_000);
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(0),
                "changing faction resets the page");

            _buildMenu.Sync(true, new EntityId(901), FactionId.USA, credits: 5_000);
            _buildMenu.NextPageButton.onClick.Invoke();
            _buildMenu.PreviousPageButton.onClick.Invoke();
            _buildMenu.NextPage();
            _buildMenu.PreviousPage();
            _buildMenu.NextPageButton.onClick.Invoke();
            _buildMenu.PreviousPageButton.onClick.Invoke();
            Assert.That(
                () =>
                {
                    _buildMenu.NextPageButton.onClick.Invoke();
                    _buildMenu.PreviousPageButton.onClick.Invoke();
                    _buildMenu.NextPage();
                    _buildMenu.PreviousPage();
                },
                GcAssert.Not.AllocatingGCMemory(),
                "build page switching must not allocate after warm-up");
        }

        [Test]
        public void PageButtons_DoNotLetClicksReachTheWorld_ThroughRealInputPath()
        {
            // A live own unit is selected; a click on the page control must be
            // swallowed by the HUD gate (not clear the selection or issue a move).
            Assert.That(
                _world.ApplyAdd(new DeltaAddRecord(
                    new EntityId(1), LocalPlayer, new WorldPointMm(-40_000, -40_000), 600,
                    false, default, default, false, UnitKinds.Tank, BuilderBlueprint)),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            _pool.Warmup(UnitKinds.Tank, _pool.OwnedCount(UnitKinds.Tank) + 1);
            _tick += 2;
            _tickBuffer.CaptureTick((ulong)_tick, _world);
            _binder.Render(1f);
            var slot = -1;
            for (var index = 0; index < _world.Capacity; index++)
            {
                if (_world.TryGetSlotState(index, out var state) &&
                    state.Entity.Value == 1UL)
                {
                    slot = index;
                    break;
                }
            }

            Assert.That(slot, Is.GreaterThanOrEqualTo(0));
            _selection.AddSelected(new EntityId(1), slot);
            Assert.That(_selection.SelectedCount, Is.EqualTo(1), "setup: one own unit selected");

            _productionMenu.Sync(
                true, new EntityId(1000), FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);
            Assert.That(_productionMenu.IsVisible, Is.True);
            _blocker.Refresh();
            Assert.That(_blocker.BlockingCount, Is.GreaterThan(0),
                "the visible menu panel registers a blocking rectangle");

            var driverGo = AddComponent<UnitSelectionDriver>("Selection Driver");
            driverGo.PointerProjector = _projector;
            driverGo.SetInputManager(_input);
            driverGo.Configure(_selection, _sink);
            driverGo.SetHudBlocker(_blocker);

            var buttonCenter = ScreenCenterOf(_productionMenu.NextPageButton.transform as RectTransform);
            Assert.That(_blocker.IsPointerOverHud(buttonCenter), Is.True,
                $"page button centre {buttonCenter} must fall inside the registered HUD rect");
            _input.SetMockMousePosition(buttonCenter);
            _input.SetMockMouseButton(0, down: true, pressed: true, up: false);
            driverGo.ManualUpdate(0.0);
            _input.SetMockMouseButton(0, down: false, pressed: false, up: true);
            driverGo.ManualUpdate(1.0 / 60.0);

            Assert.That(_selection.SelectedCount, Is.EqualTo(1),
                "clicking the < / > control must not clear the selection behind it");
            Assert.That(_sink.Commands, Is.Empty,
                "and must not emit a battlefield order");

            // The gate is what makes that true: removing it lets the same click through.
            driverGo.SetHudBlocker(null);
            _input.SetMockMouseButton(0, down: true, pressed: true, up: false);
            driverGo.ManualUpdate(2.0 / 60.0);
            _input.SetMockMouseButton(0, down: false, pressed: false, up: true);
            driverGo.ManualUpdate(3.0 / 60.0);
            Assert.That(_selection.SelectedCount, Is.EqualTo(0),
                "positive control: without the HUD gate the same pixel is a world click");
        }

        [Test]
        public void ProductionPaging_UnavailableButtonsAndHotkeys_DoNotEmitOrConsumeSequence()
        {
            var entity = new EntityId(1200);
            _productionMenu.RequestedTick = 55;
            _productionMenu.Sync(
                true, entity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);

            // Positive control on page 1: sequence 1.
            Assert.That(_productionMenu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_sink.Commands[^1].Header.Sequence, Is.EqualTo(1u));
            Assert.That(_sink.Commands[^1].Blueprint, Is.EqualTo(_productionMenu.GetVisibleEntry(0).Id));

            // Insufficient credits, page 1: no mouse/hotkey order on any slot.
            _productionMenu.Sync(
                true, entity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 100,
                hasDigest: false, digest: default);
            var before = _sink.Commands.Count;
            for (var slot = 0; slot < _productionMenu.VisibleSlotCount; slot++)
            {
                Assert.That(_productionMenu.GetUnitButton(slot).interactable, Is.False);
                Assert.That(_productionMenu.TryOrderUnitBySlot(slot), Is.False);
                _productionMenu.GetUnitButton(slot).onClick.Invoke();
            }

            Assert.That(_sink.Commands.Count, Is.EqualTo(before),
                "insufficient credits: neither hotkey nor click emits a command");

            // Insufficient credits, page 2.
            _productionMenu.NextPageButton.onClick.Invoke();
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));
            for (var slot = 0; slot < _productionMenu.VisibleSlotCount; slot++)
            {
                Assert.That(_productionMenu.GetUnitButton(slot).interactable, Is.False);
                Assert.That(_productionMenu.TryOrderUnitBySlot(slot), Is.False);
                _productionMenu.GetUnitButton(slot).onClick.Invoke();
            }

            Assert.That(_sink.Commands.Count, Is.EqualTo(before),
                "page 2 also refuses unavailable orders");

            // Full queue (9/9), page 2: still no order and the page is preserved.
            _productionMenu.Sync(
                true, entity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: true,
                digest: new PlayerQueueDigestEntry(entity.Value, 9, 101, 0));
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));
            for (var slot = 0; slot < _productionMenu.VisibleSlotCount; slot++)
            {
                Assert.That(_productionMenu.GetUnitButton(slot).interactable, Is.False);
                Assert.That(_productionMenu.TryOrderUnitBySlot(slot), Is.False);
                _productionMenu.GetUnitButton(slot).onClick.Invoke();
            }

            Assert.That(_sink.Commands.Count, Is.EqualTo(before),
                "a full queue blocks both pages' mouse and hotkey paths");

            // Full queue, page 1 too.
            _productionMenu.PreviousPageButton.onClick.Invoke();
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(0));
            for (var slot = 0; slot < _productionMenu.VisibleSlotCount; slot++)
            {
                Assert.That(_productionMenu.GetUnitButton(slot).interactable, Is.False);
                Assert.That(_productionMenu.TryOrderUnitBySlot(slot), Is.False);
                _productionMenu.GetUnitButton(slot).onClick.Invoke();
            }

            Assert.That(_sink.Commands.Count, Is.EqualTo(before));

            // Empty last page slot is also guarded (page 2 slot 4 = index 7).
            _productionMenu.NextPageButton.onClick.Invoke();
            Assert.That(_productionMenu.VisibleSlotCount, Is.EqualTo(3));
            Assert.That(_productionMenu.TryOrderUnitBySlot(3), Is.False);
            _productionMenu.GetUnitButton(3).onClick.Invoke();
            Assert.That(_sink.Commands.Count, Is.EqualTo(before),
                "empty slot emits nothing");

            // Positive control after queue clears: page stays 2, sequence advances
            // from 1 to 2 (failed attempts spent no sequence at all).
            _productionMenu.Sync(
                true, entity, FactoryBlueprint, OwnedBuildingStatus.Operational,
                progressMilli: 0, credits: 1_000_000,
                hasDigest: true,
                digest: new PlayerQueueDigestEntry(entity.Value, 0, 0, 0));
            Assert.That(_productionMenu.CurrentPage, Is.EqualTo(1));
            Assert.That(_productionMenu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_sink.Commands[^1].Header.Sequence, Is.EqualTo(2u),
                "failed hotkey/click attempts consumed no sequence");
            Assert.That(_sink.Commands[^1].Blueprint,
                Is.EqualTo(_productionMenu.GetVisibleEntry(0).Id));

            _productionMenu.GetUnitButton(1).onClick.Invoke();
            Assert.That(_sink.Commands[^1].Header.Sequence, Is.EqualTo(3u));
            Assert.That(_sink.Commands[^1].Blueprint,
                Is.EqualTo(_productionMenu.GetVisibleEntry(1).Id));
        }

        [Test]
        public void BuildPaging_UnavailableButtonsAndHotkeys_DoNotStartPlacementOrConsumeSequence()
        {
            var builder = new EntityId(1300);
            _buildMenu.Sync(true, builder, FactionId.USA, credits: 100);
            Assert.That(_buildMenu.PageCount, Is.EqualTo(2));
            for (var page = 0; page < _buildMenu.PageCount; page++)
            {
                if (page > 0)
                {
                    _buildMenu.NextPageButton.onClick.Invoke();
                }

                for (var slot = 0; slot < _buildMenu.VisibleSlotCount; slot++)
                {
                    Assert.That(_buildMenu.GetSlotButton(slot).interactable, Is.False,
                        $"page {page} slot {slot} must be greyed without credits");
                    Assert.That(_buildMenu.TryStartPlacementBySlot(slot), Is.False,
                        $"hotkey cannot start unavailable placement (page {page}, slot {slot})");
                    _buildMenu.GetSlotButton(slot).onClick.Invoke();
                    Assert.That(_controller.IsPlacing, Is.False,
                        $"click cannot start unavailable placement (page {page}, slot {slot})");
                }
            }

            Assert.That(_sink.Commands, Is.Empty);

            // Positive control: enough credits, page 1, confirm the real build
            // through the placement controller. The first command must still carry
            // sequence 1 — unavailable attempts consumed nothing.
            _buildMenu.PreviousPageButton.onClick.Invoke();
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(0));
            _buildMenu.Sync(true, builder, FactionId.USA, credits: 1_000_000);
            Assert.That(_buildMenu.TryStartPlacementBySlot(0), Is.True);
            Assert.That(_controller.IsPlacing, Is.True);
            Assert.That(_controller.ActiveBlueprint, Is.EqualTo(_buildMenu.GetVisibleEntry(0).Id));

            _input.SetMockMode(true);
            _input.SetMockMousePosition(
                _projector.ScreenForWorld(new Vector3(-20f, 0f, -20f)));
            _input.SetMockMouseButton(0, false, false, true);
            _controller.ManualUpdate(5UL, 1_000_000);
            _input.SetMockMouseButton(0, false, false, false);

            Assert.That(_sink.Commands.Count, Is.EqualTo(1));
            Assert.That(_sink.Commands[0].Kind, Is.EqualTo(GameCommandType.Build));
            Assert.That(_sink.Commands[0].Header.Sequence, Is.EqualTo(1u),
                "unavailable placement attempts consumed no sequence");
            Assert.That(_sink.Commands[0].Builder, Is.EqualTo(builder));
            Assert.That(_sink.Commands[0].Blueprint,
                Is.EqualTo(_buildMenu.GetVisibleEntry(0).Id));

            // Positive control on page 2: empty slots 4/5 stay blocked and consume
            // neither placement nor sequence; slot 0 starts and confirms with the
            // page-2 BlueprintId and the next sequence (2).
            _buildMenu.NextPageButton.onClick.Invoke();
            Assert.That(_buildMenu.CurrentPage, Is.EqualTo(1));
            for (var slot = _buildMenu.VisibleSlotCount; slot < BuildMenuPresenter.MaxButtons; slot++)
            {
                Assert.That(_buildMenu.TryStartPlacementBySlot(slot), Is.False);
                _buildMenu.GetSlotButton(slot).onClick.Invoke();
                Assert.That(_controller.IsPlacing, Is.False);
            }

            var page2Entry = _buildMenu.GetVisibleEntry(0);
            Assert.That(_buildMenu.TryStartPlacementBySlot(0), Is.True);
            Assert.That(_controller.ActiveBlueprint, Is.EqualTo(page2Entry.Id));
            _input.SetMockMouseButton(0, false, false, true);
            _controller.ManualUpdate(6UL, 1_000_000);
            _input.SetMockMouseButton(0, false, false, false);
            Assert.That(_controller.IsPlacing, Is.False);
            Assert.That(_sink.Commands.Count, Is.EqualTo(2));
            Assert.That(_sink.Commands[1].Header.Sequence, Is.EqualTo(2u),
                "empty-slot attempts on page 2 consumed no sequence");
            Assert.That(_sink.Commands[1].Blueprint, Is.EqualTo(page2Entry.Id));
        }

        [Test]
        public void ButtonLabels_LongNamesAndPrices_RenderFullyInside44x36()
        {
            var names = new HashSet<string>();
            for (var factionIndex = 0; factionIndex < 5; factionIndex++)
            {
                var faction = FactionForIndex(factionIndex);
                var producers = new[]
                {
                    FactionRosterCompletenessValidator.GetHqBlueprintId(faction),
                    BarracksForFaction(faction),
                    FactoryForFaction(faction),
                };
                foreach (var producerId in producers)
                {
                    var entity = new EntityId((ulong)(++_selectedCounter));
                    _productionMenu.Sync(
                        true, entity, new BlueprintId(producerId), OwnedBuildingStatus.Operational,
                        progressMilli: 0, credits: 1_000_000,
                        hasDigest: false, digest: default);
                    for (var page = 0; page < _productionMenu.PageCount; page++)
                    {
                        if (page > 0)
                        {
                            _productionMenu.NextPageButton.onClick.Invoke();
                        }

                        for (var slot = 0; slot < _productionMenu.VisibleSlotCount; slot++)
                        {
                            var label = _productionMenu.GetUnitLabel(slot);
                            Assert.That(label, Is.Not.Null);
                            AssertLabelFits(label, "production " + producerId + " slot " + slot);
                            var name = label.text.Substring(0, label.text.IndexOf('\n'));
                            names.Add(name);
                        }
                    }
                }

                var builder = new EntityId((ulong)(++_selectedCounter));
                _buildMenu.Sync(true, builder, faction, credits: 1_000_000);
                for (var page = 0; page < _buildMenu.PageCount; page++)
                {
                    if (page > 0)
                    {
                        _buildMenu.NextPageButton.onClick.Invoke();
                    }

                    for (var slot = 0; slot < _buildMenu.VisibleSlotCount; slot++)
                    {
                        var label = _buildMenu.GetSlotLabel(slot);
                        Assert.That(label, Is.Not.Null);
                        AssertLabelFits(label, "build " + faction + " slot " + slot);
                        var name = label.text.Substring(0, label.text.IndexOf('\n'));
                        names.Add(name);
                    }
                }
            }

            Assert.That(names, Does.Contain("Coalition Logistics Hub"));
            Assert.That(names, Does.Contain("Missile Defender"));
            Assert.That(names, Does.Contain("Propaganda Tower"));
        }

        [Test]
        public void HudButtonLabelFit_AccountsForCanvasPixelsPerUnit_At075_1_15_2()
        {
            var samples = new[]
            {
                "Coalition Logistics Hub\n$2000",
                "Missile Defender\n$300",
                "Propaganda Tower\n$900",
                "Pathfinder\n$1500",
            };
            var scales = new[] { 0.75f, 1f, 1.5f, 2f };
            var chosenBySample = new int[samples.Length, scales.Length];

            for (var scaleIndex = 0; scaleIndex < scales.Length; scaleIndex++)
            {
                var scale = scales[scaleIndex];
                var canvasObject = new GameObject($"FitCanvas_{scale}", typeof(RectTransform));
                canvasObject.transform.SetParent(Root().transform, false);
                _created.Add(canvasObject);
                var canvas = canvasObject.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.scaleFactor = scale;

                for (var sampleIndex = 0; sampleIndex < samples.Length; sampleIndex++)
                {
                    var text = samples[sampleIndex];
                    var labelObject = new GameObject(
                        $"FitLabel_{scaleIndex}_{sampleIndex}", typeof(RectTransform));
                    labelObject.transform.SetParent(canvasObject.transform, false);
                    var rect = labelObject.GetComponent<RectTransform>();
                    rect.anchorMin = Vector2.zero;
                    rect.anchorMax = Vector2.zero;
                    rect.pivot = Vector2.zero;
                    rect.sizeDelta = new Vector2(44f, 36f);
                    var label = labelObject.AddComponent<Text>();
                    label.font = PermanentHudPresenter.ResolveFont(null);
                    label.fontSize = 9;
                    label.color = Color.white;
                    label.raycastTarget = false;
                    label.text = text;

                    Assert.That(label.pixelsPerUnit, Is.EqualTo(scale).Within(0.001f),
                        "WorldSpace canvas scaleFactor drives Text.pixelsPerUnit");
                    HudButtonLabelFit.Apply(label, text, 9);
                    chosenBySample[sampleIndex, scaleIndex] = label.fontSize;

                    // Verify actual generated glyph geometry the way Text.OnPopulateMesh
                    // consumes it: TextGenerator pixels divided by pixelsPerUnit.
                    var settings = label.GetGenerationSettings(rect.rect.size);
                    var generator = new TextGenerator();
                    generator.Populate(text, settings);
                    Assert.That(generator.characterCountVisible, Is.EqualTo(text.Length),
                        $"scale {scale}: '{text}' clipped");
                    var unitsPerPixel = 1f / label.pixelsPerUnit;
                    var minX = float.MaxValue;
                    var minY = float.MaxValue;
                    var maxX = float.MinValue;
                    var maxY = float.MinValue;
                    var verts = generator.verts;
                    for (var index = 0; index < verts.Count; index++)
                    {
                        var local = verts[index].position * unitsPerPixel;
                        if (local.x < minX) minX = local.x;
                        if (local.x > maxX) maxX = local.x;
                        if (local.y < minY) minY = local.y;
                        if (local.y > maxY) maxY = local.y;
                    }

                    Assert.That(minX, Is.GreaterThanOrEqualTo(-0.5f), $"scale {scale} left");
                    Assert.That(maxX, Is.LessThanOrEqualTo(44f + 0.5f), $"scale {scale} right");
                    Assert.That(minY, Is.GreaterThanOrEqualTo(-0.5f), $"scale {scale} bottom");
                    Assert.That(maxY, Is.LessThanOrEqualTo(36f + 0.5f), $"scale {scale} top");
                }

                // Glyph rasterization/hinting may differ by a pixel at fractional
                // scales, so each scale only guarantees its own local-unit fit;
                // every chosen size must stay inside the declared fit range.
                for (var sampleIndex = 0; sampleIndex < samples.Length; sampleIndex++)
                {
                    Assert.That(chosenBySample[sampleIndex, scaleIndex],
                        Is.InRange(HudButtonLabelFit.MinFontSize, 9),
                        $"font range at scale {scale}");
                }
            }
        }

        private static void AssertLabelFits(Text label, string context)
        {
            var rect = label.rectTransform.rect;
            Assert.That(rect.width, Is.EqualTo(44f).Within(0.01f), context + " width");
            Assert.That(rect.height, Is.EqualTo(36f).Within(0.01f), context + " height");
            Assert.That(label.text, Does.Contain("\n$"), context + " price line present");

            var settings = label.GetGenerationSettings(rect.size);
            var generator = new TextGenerator();
            generator.Populate(label.text, settings);

            Assert.That(
                generator.characterCountVisible,
                Is.EqualTo(label.text.Length),
                $"{context}: text '{label.text.Replace("\n", " | ")}' is clipped/truncated");
            Assert.That(generator.verts.Count, Is.GreaterThan(0), context + " has glyph geometry");

            var minX = float.MaxValue;
            var minY = float.MaxValue;
            var maxX = float.MinValue;
            var maxY = float.MinValue;
            var verts = generator.verts;
            for (var index = 0; index < verts.Count; index++)
            {
                var position = verts[index].position;
                if (position.x < minX) minX = position.x;
                if (position.x > maxX) maxX = position.x;
                if (position.y < minY) minY = position.y;
                if (position.y > maxY) maxY = position.y;
            }

            Assert.That(minX, Is.GreaterThanOrEqualTo(-0.5f),
                $"{context}: '{label.text}' overflows left ({minX})");
            Assert.That(maxX, Is.LessThanOrEqualTo(rect.width + 0.5f),
                $"{context}: '{label.text}' overflows right ({maxX} > {rect.width})");
            Assert.That(minY, Is.GreaterThanOrEqualTo(-0.5f),
                $"{context}: '{label.text}' overflows bottom ({minY})");
            Assert.That(maxY, Is.LessThanOrEqualTo(rect.height + 0.5f),
                $"{context}: '{label.text}' overflows top ({maxY} > {rect.height})");
        }

        // ---------------------------------------------------------------- helpers

        private static byte FactionForIndex(int index) => index switch
        {
            0 => FactionId.USA,
            1 => FactionId.China,
            2 => FactionId.GLA,
            3 => FactionId.Russia,
            _ => FactionId.NATO,
        };

        private static ushort BarracksForFaction(byte faction) => faction switch
        {
            FactionId.USA => 113,
            FactionId.China => 213,
            FactionId.GLA => 312,
            FactionId.Russia => 413,
            _ => 513,
        };

        private static ushort FactoryForFaction(byte faction) => faction switch
        {
            FactionId.USA => 114,
            FactionId.China => 214,
            FactionId.GLA => 313,
            FactionId.Russia => 414,
            _ => 514,
        };

        private static Vector2 ScreenCenterOf(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            return new Vector2(
                (corners[0].x + corners[2].x) * 0.5f,
                (corners[0].y + corners[2].y) * 0.5f);
        }

        private GameObject Root()
        {
            var root = new GameObject("Subpacket3B2MenuPagingTests_Root");
            _created.Add(root);
            return root;
        }

        private T AddComponent<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root().transform, false);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private sealed class RecordingSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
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
