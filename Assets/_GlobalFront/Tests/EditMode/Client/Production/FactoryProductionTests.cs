using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using UnityEngine.UI;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;
using ReconnectResult = GlobalFront.Core.Reconnect.ReconnectResult;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Tests.EditMode.Client.Production
{
    /// <summary>
    /// The factory production slice's contracts (ТЗ 6.1-C), stated as tests:
    ///
    /// <list type="number">
    /// <item><description>the Produce and Cancel submissions end to end — the
    /// network channel's pre-flight gate and wire bytes, and the loopback channel
    /// reaching <c>TryScheduleProduction</c> and <c>TryOrderCancel</c> through the
    /// session gate;</description></item>
    /// <item><description>the production menu — a completed factory or barracks
    /// raises its faction's unit buttons (greyed by credits and queue capacity),
    /// the digest-driven queue readout, and the cancel that targets the head slot;
    /// a building frame raises [CANCEL CONSTRUCTION];</description></item>
    /// <item><description>OD-24 — a steady frame of the menu writes nothing and
    /// allocates nothing.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class FactoryProductionTests
    {
        private static readonly PlayerId LocalPlayer = new PlayerId(1);
        private static readonly SessionId TestSession =
            new SessionId(new Guid("11111111-2222-3333-4444-555555555555"));
        private static readonly MatchId TestMatch = new MatchId(98765432101234UL);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId FactoryBlueprint = new BlueprintId(114);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);
        private static readonly BlueprintId RangerBlueprint = new BlueprintId(100);

        private readonly List<GameObject> _created = new List<GameObject>();

        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitSelectionController _selection;
        private RecordingCommandSink _sink;
        private IBlueprintCatalog _catalog;
        private ProductionMenuPresenter _menu;

        [SetUp]
        public void SetUp()
        {
            _pool = new UnitViewPool(Root().transform);
            _world = new ClientReplicationWorld(64);
            _selection = new UnitSelectionController(
                new UnitViewBinder(_pool, _world,
                    new UnitViewTickBuffer(64, 1, UnitCatalog.Default)),
                _world,
                LocalPlayer);
            _sink = new RecordingCommandSink();
            _catalog = DefaultBlueprintCatalog.Create();

            var menu = AddHarnessComponent<ProductionMenuPresenter>("Production Menu");
            Assert.That(menu.Build(), Is.True);
            menu.Configure(_catalog, _selection, _sink);
            _menu = menu;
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
            _world = null;
            _selection = null;
            _sink = null;
            _catalog = null;
            _menu = null;
        }

        // -------------------------------------------------------- command path

        [Test]
        public void NetworkChannel_TrySubmitProduce_RejectsWhenNotEstablished()
        {
            // A fresh endpoint on purpose: the pre-flight gate must refuse before
            // any wire byte exists.
            var channel = new NetworkCommandChannel(new ClientTransportEndpoint(new CaptureCarrier()));

            var rejection = channel.TrySubmitProduce(
                BuildHeader(LocalPlayer), new EntityId(900), RangerBlueprint);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.SessionRejected));
        }

        [Test]
        public void NetworkChannel_TrySubmitProduce_RejectsInvalidFactoryAndBlueprint()
        {
            var channel = new NetworkCommandChannel(EstablishedEndpoint(new CaptureCarrier()));

            Assert.That(
                channel.TrySubmitProduce(BuildHeader(LocalPlayer), default, RangerBlueprint),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a produce without a factory has nothing to queue in");
            Assert.That(
                channel.TrySubmitProduce(
                    BuildHeader(LocalPlayer), new EntityId(900), BlueprintId.None),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a produce without a blueprint queues nothing");
        }

        [Test]
        public void NetworkChannel_TrySubmitProduce_EncodesAndSendsThroughEstablishedEndpoint()
        {
            var carrier = new CaptureCarrier();
            var channel = new NetworkCommandChannel(EstablishedEndpoint(carrier));

            var rejection = channel.TrySubmitProduce(
                BuildHeader(LocalPlayer), new EntityId(900), RangerBlueprint);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(carrier.Sent.Count, Is.EqualTo(1), "exactly one transport message");

            // The endpoint frames the command inside a transport message; the
            // command wire bytes start after the 13-byte message header.
            var decoded = CommandWireCodec.TryDecode(
                carrier.Sent[0],
                TransportProtocol.MessageHeaderSize,
                carrier.Sent[0].Length - TransportProtocol.MessageHeaderSize,
                out var command,
                out var error);
            Assert.That(decoded, Is.True, $"the sent bytes must decode: {error}");
            Assert.That(command.Header.Type, Is.EqualTo(GameCommandType.Produce));
            Assert.That(command.SubjectEntity, Is.EqualTo(new EntityId(900)));
            Assert.That(command.Blueprint, Is.EqualTo(RangerBlueprint));
        }

        [Test]
        public void NetworkChannel_TrySubmitCancel_RejectsInvalidInput()
        {
            var channel = new NetworkCommandChannel(EstablishedEndpoint(new CaptureCarrier()));

            Assert.That(
                channel.TrySubmitCancel(
                    BuildHeader(LocalPlayer, type: GameCommandType.Cancel), default, 0),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a cancel without a target cancels nothing");
            Assert.That(
                channel.TrySubmitCancel(
                    BuildHeader(LocalPlayer), new EntityId(900), slotIndex: 9),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "the wire accepts nine queue slots (0..8) plus the construction frame (-1)");
        }

        [TestCase(-1)]
        [TestCase(2)]
        public void NetworkChannel_TrySubmitCancel_EncodesAndSends(int slotIndex)
        {
            var carrier = new CaptureCarrier();
            var channel = new NetworkCommandChannel(EstablishedEndpoint(carrier));

            var rejection = channel.TrySubmitCancel(
                BuildHeader(LocalPlayer, type: GameCommandType.Cancel), new EntityId(900), slotIndex);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(carrier.Sent.Count, Is.EqualTo(1));

            var decoded = CommandWireCodec.TryDecode(
                carrier.Sent[0],
                TransportProtocol.MessageHeaderSize,
                carrier.Sent[0].Length - TransportProtocol.MessageHeaderSize,
                out var command,
                out var error);
            Assert.That(decoded, Is.True, $"the sent bytes must decode: {error}");
            Assert.That(command.Header.Type, Is.EqualTo(GameCommandType.Cancel));
            Assert.That(command.SubjectEntity, Is.EqualTo(new EntityId(900)));
            Assert.That(command.SlotIndex, Is.EqualTo(slotIndex));
        }

        // ----------------------------------------------------- loopback path

        [Test]
        public void LocalChannel_TrySubmitProduce_EnqueuesInMatchServer()
        {
            var (server, host, session, factory, player) = StartFactoryMatch();
            var channel = new LocalCommandChannel(host, session);

            Assert.That(_catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);
            var rejection = channel.TrySubmitProduce(
                BuildHeader(player, sequence: 1, tick: server.CurrentTick + 1), factory, RangerBlueprint);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None));
            // Audit finding 03: acceptance books the order; it enqueues and debits
            // at the requested tick, not at receipt.
            Assert.That(
                server.Production.TryGetBuildingState(factory.Value, out var atReceipt) && atReceipt.QueueCount == 0,
                Is.True, "receipt must not enqueue");
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(10_000), "receipt must not debit");
            server.ExecuteTicks(1);
            Assert.That(
                server.Production.TryGetBuildingState(factory.Value, out var state), Is.True);
            Assert.That(state.QueueCount, Is.EqualTo(1), "the order must sit in the factory's queue");
            Assert.That(
                server.Economy.GetCredits(player), Is.EqualTo(10_000 - ranger.Cost),
                "the production cost is debited at the execution tick");
        }

        [Test]
        public void LocalChannel_TrySubmitProduce_RejectsWhenQueueFull()
        {
            var (server, host, session, factory, player) = StartFactoryMatch();
            var channel = new LocalCommandChannel(host, session);
            Assert.That(_catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);

            // Audit finding 03: the free slot is decided at the execution tick,
            // so all ten orders are accepted into the schedule; the tenth refuses
            // dynamically at T (the nine earlier ones filled the queue first).
            var observer = new GlobalFront.Tests.EditMode.Server.RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            for (var slot = 0; slot < 10; slot++)
            {
                Assert.That(
                    channel.TrySubmitProduce(
                        BuildHeader(player, sequence: (uint)(slot + 1), tick: server.CurrentTick + 1),
                        factory, RangerBlueprint),
                    Is.EqualTo(MatchCommandRejection.None),
                    $"slot {slot} must accept into the schedule");
            }

            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(10_000), "no debit at receipt");
            server.ExecuteTicks(1);

            Assert.That(server.Production.TryGetBuildingState(factory.Value, out var state), Is.True);
            Assert.That(state.QueueCount, Is.EqualTo(9), "nine orders took the nine slots");
            Assert.That(observer.TryFind(10, out var tenth), Is.True);
            Assert.That(tenth.Rejection, Is.EqualTo(MatchCommandRejection.ProductionQueueFull),
                "the tenth order refuses dynamically at T");
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(10_000 - 9 * ranger.Cost),
                "the refused tenth order nets zero against the wallet");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void LocalChannel_TrySubmitCancel_ConstructionSlot_RefundsAndFreesTheCell()
        {
            var (server, host, session, factory, player) = StartBuilderMatch();
            var channel = new LocalCommandChannel(host, session);
            // Audit finding 03: the deferred build/cancel now run on execution
            // ticks. A far-away passive opponent keeps the two-owner simulation
            // running across those ticks (a single-owner roster resolves Victory).
            server.SpawnUnit(
                new PlayerId(2), new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var barracks), Is.True);

            var buildHeader = BuildHeader(player, sequence: 1, tick: server.CurrentTick + 1, GameCommandType.Build);
            Assert.That(
                channel.TrySubmitBuild(buildHeader, factory, BarracksBlueprint, 4, 4),
                Is.EqualTo(MatchCommandRejection.None));
            // Audit finding 03: the build executes at the requested tick.
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no frame at receipt");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var centre = new WorldPointMm(4 * 500 + 250, 4 * 500 + 250);
            Assert.That(server.Placement.IsPointOccupied(centre), Is.True,
                "the frame occupies its cells from the execution tick");

            var afterBuild = server.Economy.GetCredits(player);

            // The cancel targets the SITE the build gate allocated, not the builder
            // that walks to it.
            var siteEntity = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            var cancelHeader = BuildHeader(player, sequence: 2, tick: server.CurrentTick + 1, GameCommandType.Cancel);
            Assert.That(
                channel.TrySubmitCancel(cancelHeader, siteEntity, slotIndex: -1),
                Is.EqualTo(MatchCommandRejection.None));

            // Audit finding 03: the cancel executes at the requested tick.
            Assert.That(server.Construction.Count, Is.EqualTo(1), "the site still stands at receipt");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the site is gone");
            Assert.That(server.Placement.IsPointOccupied(centre), Is.False,
                "the grid cells are freed");
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(afterBuild + barracks.Cost),
                "the construction cancel refunds in full");
        }

        [Test]
        public void LocalChannel_TrySubmitCancel_ProductionSlot_Refunds()
        {
            var (server, host, session, factory, player) = StartFactoryMatch();
            var channel = new LocalCommandChannel(host, session);
            // Audit finding 03: a far-away passive opponent keeps the two-owner
            // simulation running across the produce/cancel execution ticks.
            server.SpawnUnit(
                new PlayerId(2), new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);
            Assert.That(_catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);

            Assert.That(
                channel.TrySubmitProduce(
                    BuildHeader(player, sequence: 1, tick: server.CurrentTick + 1),
                    factory, RangerBlueprint),
                Is.EqualTo(MatchCommandRejection.None));
            // Audit finding 03: the produce debits at the execution tick.
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(10_000), "no debit at receipt");
            server.ExecuteTicks(1);
            var afterProduce = server.Economy.GetCredits(player);
            Assert.That(afterProduce, Is.EqualTo(10_000 - ranger.Cost));

            Assert.That(
                channel.TrySubmitCancel(
                    BuildHeader(player, sequence: 2, tick: server.CurrentTick + 1, GameCommandType.Cancel),
                    factory, slotIndex: 0),
                Is.EqualTo(MatchCommandRejection.None));

            // Audit finding 03: the cancel refunds at the execution tick.
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(afterProduce), "no refund at receipt");
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(player), Is.EqualTo(10_000),
                "the production cancel refunds in full");
            Assert.That(
                server.Production.TryGetBuildingState(factory.Value, out var state), Is.True);
            Assert.That(state.QueueCount, Is.EqualTo(0));
        }

        // ------------------------------------------------------- production menu

        [Test]
        public void ProductionMenu_ShowsForCompletedFactoryOnly()
        {
            // A completed barracks (full health) → production mode.
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production));
            Assert.That(_menu.IsVisible, Is.True);

            // A frame of the same barracks (health below the blueprint maximum) →
            // construction mode.
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Construction, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Construction));
        }

        [Test]
        public void ProductionMenu_HidesWhenNothingOrNonProductionSelected()
        {
            _menu.Sync(false, default, BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.False);

            // A builder is not a production building.
            _menu.Sync(true, new EntityId(11), BuilderBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.False);

            // Audit subpackage 3B-2 (finding 10): a completed HQ is now a
            // production building — it raises the menu with its own builder.
            _menu.Sync(true, new EntityId(12), new BlueprintId(110), OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.True);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production));
        }

        [Test]
        public void ProductionMenu_HidesForCompletedSupportAndDefenseBuildings()
        {
            // Non-production completed buildings still stay hidden (the
            // 3B-2 HQ migration must not widen the production classification).
            _menu.Sync(true, new EntityId(13), new BlueprintId(112), OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.False, "supply center is not a production building");

            _menu.Sync(true, new EntityId(14), new BlueprintId(111), OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.False, "power plant is not a production building");

            _menu.Sync(true, new EntityId(15), new BlueprintId(116), OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.IsVisible, Is.False, "defense is not a production building");
        }

        [Test]
        public void ProductionMenu_OffersFactionUnitsForTheBuildingRole()
        {
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);

            Assert.That(_menu.EntryCount, Is.GreaterThan(0));
            for (var slot = 0; slot < _menu.EntryCount; slot++)
            {
                Assert.That(_menu.GetEntry(slot).Category, Is.EqualTo(BlueprintCategory.Infantry),
                    "a barracks offers infantry");
                Assert.That(_menu.GetEntry(slot).Faction, Is.EqualTo(FactionId.USA));
                Assert.That(_menu.GetUnitLabel(slot).text, Does.Contain("$"));
            }

            Assert.That(_menu.GetEntry(0).Id, Is.EqualTo(RangerBlueprint),
                "the lowest USA infantry id is the first button");

            // A completed war factory offers vehicles instead.
            _menu.Sync(true, new EntityId(11), FactoryBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.EntryCount, Is.GreaterThan(0));
            for (var slot = 0; slot < _menu.EntryCount; slot++)
            {
                Assert.That(_menu.GetEntry(slot).Category, Is.EqualTo(BlueprintCategory.Vehicle),
                    "a war factory offers vehicles");
            }
        }

        [Test]
        public void ProductionMenu_GreysButtonsByCreditsAndQueueCapacity()
        {
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 0,
                hasDigest: false, digest: default);
            Assert.That(_menu.GetUnitButton(0).interactable, Is.False,
                "no credits, no order");

            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 1_000_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.GetUnitButton(0).interactable, Is.True);

            var fullQueue = new PlayerQueueDigestEntry(
                buildingEntityId: 10, queueCount: 9, headBlueprintId: 100, headRemainingTicks: 50);
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 1_000_000,
                hasDigest: true, digest: fullQueue);
            Assert.That(_menu.GetUnitButton(0).interactable, Is.False,
                "a full queue (9 slots) refuses orders before the server has to");
        }

        [Test]
        public void ProductionMenu_ReflectsTheSyncDigestQueueState()
        {
            Assert.That(_catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);
            var halfDone = new PlayerQueueDigestEntry(
                buildingEntityId: 10, queueCount: 3,
                headBlueprintId: RangerBlueprint.Value,
                headRemainingTicks: (ushort)(ranger.BuildTimeTicks / 2));

            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: true, digest: halfDone);

            Assert.That(_menu.HeadLabel.text, Is.EqualTo(ProductionText.DisplayNameFor(ranger)));
            Assert.That(_menu.CountLabel.text, Is.EqualTo(HudStringTable.Count(3)));
            Assert.That(_menu.ProgressFill, Is.EqualTo(0.5f).Within(0.01f),
                "half the build time spent fills the bar to half");
        }

        [Test]
        public void ProductionMenu_CancelClickIssuesSlotZero()
        {
            var queued = new PlayerQueueDigestEntry(
                buildingEntityId: 10, queueCount: 2, headBlueprintId: 100, headRemainingTicks: 40);
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: true, digest: queued);
            _menu.RequestedTick = 7;

            _menu.CancelQueueButton.onClick.Invoke();

            Assert.That(_sink.Commands.Count, Is.EqualTo(1));
            var command = _sink.Commands[0];
            Assert.That(command.Kind, Is.EqualTo(GameCommandType.Cancel));
            Assert.That(command.Header.Player, Is.EqualTo(LocalPlayer));
            Assert.That(command.Header.Sequence, Is.Not.Zero);
            Assert.That(command.Target, Is.EqualTo(new EntityId(10)));
            Assert.That(command.SlotIndex, Is.EqualTo(0), "the wire digest carries only the head, so the cancel targets it");
        }

        [Test]
        public void ProductionMenu_ConstructionFrameOffersCancelConstruction()
        {
            _menu.Sync(true, new EntityId(12), BarracksBlueprint, OwnedBuildingStatus.Construction, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Construction));
            _menu.RequestedTick = 9;

            _menu.CancelConstructionButton.onClick.Invoke();

            Assert.That(_sink.Commands.Count, Is.EqualTo(1));
            var command = _sink.Commands[0];
            Assert.That(command.Kind, Is.EqualTo(GameCommandType.Cancel));
            Assert.That(command.Target, Is.EqualTo(new EntityId(12)));
            Assert.That(command.SlotIndex, Is.EqualTo(-1),
                "the construction cancel is the wire's frame slot");
        }

        [Test]
        public void ProductionMenu_SteadyFrame_IsZeroGC()
        {
            var digest = new PlayerQueueDigestEntry(
                buildingEntityId: 10, queueCount: 2, headBlueprintId: 100, headRemainingTicks: 40);
            _menu.Sync(true, new EntityId(10), BarracksBlueprint, OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: true, digest: digest);

            // Statement-bodied lambda on purpose: a value-returning one binds the
            // generic Assert.That<T> overload and NUnit throws at runtime.
            Assert.That(
                () =>
                {
                    _menu.Sync(true, new EntityId(10), BarracksBlueprint,
                        OwnedBuildingStatus.Operational, progressMilli: 0,
                        credits: 10_000, hasDigest: true, digest: digest);
                },
                Is.Not.AllocatingGCMemory(),
                "OD-24: a steady frame of the production menu — buttons, queue readout, progress — allocates nothing");
        }

        [Test]
        public void ProductionMenu_CancelButtonLabelsStretchAcrossFullButtonRectAndFitText()
        {
            Assert.That(_menu.CancelQueueButton, Is.Not.Null);
            Assert.That(_menu.CancelConstructionButton, Is.Not.Null);

            var queueButtonRect = (RectTransform)_menu.CancelQueueButton.transform;
            var queueLabel = _menu.CancelQueueButton.GetComponentInChildren<Text>(true);
            Assert.That(queueLabel, Is.Not.Null);
            Assert.That(queueLabel.text, Is.EqualTo("CANCEL"));
            Assert.That(queueLabel.rectTransform.rect.width, Is.EqualTo(queueButtonRect.rect.width).Within(0.01f),
                "CancelQueueButton Label must stretch across the full button width (not 1x1)");
            Assert.That(queueLabel.rectTransform.rect.height, Is.EqualTo(queueButtonRect.rect.height).Within(0.01f),
                "CancelQueueButton Label must stretch across the full button height (not 1x1)");
            Assert.That(queueLabel.rectTransform.rect.width, Is.GreaterThanOrEqualTo(queueLabel.preferredWidth),
                "CANCEL text must fit horizontally inside CancelQueueButton Label without clipping");
            Assert.That(queueLabel.rectTransform.rect.height, Is.GreaterThanOrEqualTo(queueLabel.preferredHeight),
                "CANCEL text must fit vertically inside CancelQueueButton Label without truncation");

            var constructionButtonRect = (RectTransform)_menu.CancelConstructionButton.transform;
            var constructionLabel = _menu.CancelConstructionButton.GetComponentInChildren<Text>(true);
            Assert.That(constructionLabel, Is.Not.Null);
            Assert.That(constructionLabel.text, Is.EqualTo("CANCEL CONSTRUCTION"));
            Assert.That(constructionLabel.rectTransform.rect.width, Is.EqualTo(constructionButtonRect.rect.width).Within(0.01f),
                "CancelConstructionButton Label must stretch across the full button width (not 1x1)");
            Assert.That(constructionLabel.rectTransform.rect.height, Is.EqualTo(constructionButtonRect.rect.height).Within(0.01f),
                "CancelConstructionButton Label must stretch across the full button height (not 1x1)");
            Assert.That(constructionLabel.rectTransform.rect.width, Is.GreaterThanOrEqualTo(constructionLabel.preferredWidth),
                "CANCEL CONSTRUCTION text must fit horizontally inside CancelConstructionButton Label without clipping");
            Assert.That(constructionLabel.rectTransform.rect.height, Is.GreaterThanOrEqualTo(constructionLabel.preferredHeight),
                "CANCEL CONSTRUCTION text must fit vertically inside CancelConstructionButton Label without truncation");
        }

        // ---------------------------------------------------------------- helpers

        private GameObject Root()
        {
            var root = new GameObject("FactoryProductionTests_Root");
            _created.Add(root);
            return root;
        }

        private T AddHarnessComponent<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root().transform, false);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private static CommandHeader BuildHeader(
            PlayerId player,
            uint sequence = 1,
            ulong tick = 1,
            GameCommandType type = GameCommandType.Produce) =>
            new CommandHeader(player, sequence, tick, type);

        /// <summary>
        /// Starts a loopback match whose local player owns one COMPLETED barracks:
        /// blueprint spawn spec (full catalog stats, so not a frame), production
        /// registry registration on demand, $10,000 on the ledger.
        /// </summary>
        private (MatchServer server, LocalMatchHost host, SessionId session, EntityId factory, PlayerId player)
            StartFactoryMatch()
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var session = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(session, match, out var player), Is.EqualTo(JoinResult.Assigned));

            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var barracks), Is.True);
            var specs = new[]
            {
                new UnitSpawnSpec(
                    player, new WorldPointMm(-40_000, -40_000), barracks.SpeedMmPerTick,
                    autoAcquireEnemies: false, unitKind: barracks.LegacyKind,
                    blueprintId: BarracksBlueprint.Value),
            };
            Assert.That(
                host.TryStartSessionMatch(match, new MatchConfig(barracks.Stats, specs), out var entityIds),
                Is.True);
            var factory = entityIds[0];
            Assert.That(server.TryRegisterProductionBuilding(factory.Value), Is.True,
                "a completed barracks registers in the production registry on demand");
            server.Economy.SetCredits(player, 10_000);
            return (server, host, session, factory, player);
        }

        /// <summary>Same loopback match, but the roster carries a builder — the
        /// construction-cancel tests order a real build through the channel.</summary>
        private (MatchServer server, LocalMatchHost host, SessionId session, EntityId builder, PlayerId player)
            StartBuilderMatch()
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var session = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(session, match, out var player), Is.EqualTo(JoinResult.Assigned));

            Assert.That(_catalog.TryGet(BuilderBlueprint.Value, out var builder), Is.True);
            var specs = new[]
            {
                new UnitSpawnSpec(
                    player, new WorldPointMm(-40_000, -40_000), builder.SpeedMmPerTick,
                    autoAcquireEnemies: false, unitKind: builder.LegacyKind,
                    blueprintId: BuilderBlueprint.Value),
            };
            Assert.That(
                host.TryStartSessionMatch(match, new MatchConfig(builder.Stats, specs), out var entityIds),
                Is.True);
            server.Economy.SetCredits(player, 10_000);
            return (server, host, session, entityIds[0], player);
        }

        private ClientTransportEndpoint EstablishedEndpoint(CaptureCarrier carrier)
        {
            carrier ??= new CaptureCarrier();
            var endpoint = new ClientTransportEndpoint(carrier);
            var assignedPlayer = new PlayerId(2);
            var response = new ReconnectResponse(
                ReconnectResult.Accepted,
                assignedPlayer,
                TestMatch,
                serverTick: 700UL,
                activeKeyframeSeq: 3);
            var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
            Assert.That(
                ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written), Is.True);
            carrier.EnqueueRaw(buffer);
            endpoint.Pump(0);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            return endpoint;
        }

        private sealed class RecordingCommandSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }

        /// <summary>
        /// A carrier that delivers what the test enqueues and captures what the
        /// endpoint sends — the same stand-in the placement tests use.
        /// </summary>
        private sealed class CaptureCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();

            public readonly List<byte[]> Sent = new List<byte[]>();

            public TransportMetrics Metrics { get; } = new TransportMetrics();

            public ITransportClock Clock { get; } = new SystemTransportClock();

            public int EventQueueDepth => _events.Count;

            public void StartServer()
            {
            }

            public int ConnectToServer(string host, int port) => 1;

            public bool Send(
                int connectionId,
                TransportChannel channel,
                byte[] data,
                int offset,
                int length)
            {
                var copy = new byte[length];
                Array.Copy(data, offset, copy, 0, length);
                Sent.Add(copy);
                return true;
            }

            public void CloseConnection(int connectionId, TransportDisconnectReason reason)
            {
            }

            public void AssignSessionToken(int connectionId, ulong token)
            {
            }

            public void Shutdown(TransportDisconnectReason reason)
            {
            }

            public void Pump(long nowMs)
            {
            }

            public bool TryDequeueEvent(out TransportEvent transportEvent)
            {
                if (_events.Count == 0)
                {
                    transportEvent = default;
                    return false;
                }

                transportEvent = _events.Dequeue();
                return true;
            }

            public void ReturnEventBuffer(byte[] buffer)
            {
            }

            public void Dispose()
            {
            }

            public void EnqueueRaw(byte[] data)
            {
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = 1,
                    Channel = TransportChannel.Control,
                    Data = data,
                    Length = data.Length,
                });
            }
        }
    }
}
