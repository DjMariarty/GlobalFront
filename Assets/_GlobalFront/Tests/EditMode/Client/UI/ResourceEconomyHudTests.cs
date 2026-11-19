using System.Collections.Generic;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Server.Transport;
using GlobalFront.Tests.EditMode.Integration.Replication;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using UnityEngine.UI;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Client.UI
{
    /// <summary>
    /// The resource and power HUD's contracts (Phase 6.1, ТЗ 6.1-A), stated as tests:
    ///
    /// <list type="number">
    /// <item><description>the model publishes a change exactly when a displayed value
    /// moved — the bridge re-serves the same payload every frame between the 1 Hz
    /// syncs, and OD-24 says those frames must reach no text and no graphic;</description></item>
    /// <item><description>the presenter renders the formats the player reads —
    /// <c>$10000</c>, <c>⚡ 5 / 0</c> — and toggles the blackout warning with the
    /// deficit, not with every frame of it;</description></item>
    /// <item><description>the panel is HUD-owned terrain: it registers its screen
    /// rectangle with the pointer blocker and takes it back on release;</description></item>
    /// <item><description>an unchanged frame allocates nothing.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class ResourceEconomyHudTests
    {
        private const byte TestPlayer = 1;
        private const byte PayloadVersion = PlayerStateSyncCodec.Version;
        private const ulong SyncTick = 20;

        private readonly List<GameObject> _created = new List<GameObject>();

        private TacticalHudPointerBlocker _blocker;
        private ClientTransportReplicationBridge _bridge;
        private ClientTransportEndpoint _endpoint;

        [SetUp]
        public void SetUp()
        {
            _blocker = new TacticalHudPointerBlocker();
            _bridge = new ClientTransportReplicationBridge(
                new FakeReplicationUplink(), new ClientReplicationReceiver(64));
            _endpoint = new ClientTransportEndpoint(new StubCarrier());
        }

        [TearDown]
        public void TearDown()
        {
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
            _blocker = null;
            _bridge = null;
            _endpoint = null;
        }

        [Test]
        public void UpdateFromPayload_FirstPayloadIsDirty()
        {
            var state = new ResourceEconomyHudState();

            Assert.That(state.HasState, Is.False, "no sync has arrived yet");
            Assert.That(state.UpdateFromPayload(Payload()), Is.True,
                "the first payload turns the panel from placeholders into numbers");

            Assert.That(state.HasState, Is.True);
            Assert.That(state.Credits, Is.EqualTo(10000));
            Assert.That(state.TotalHarvestedCredits, Is.EqualTo(10000));
            Assert.That(state.PowerProduced, Is.EqualTo(5));
            Assert.That(state.PowerConsumed, Is.EqualTo(0));
            Assert.That(state.IsLowPower, Is.False);
        }

        [Test]
        public void UpdateFromPayload_IdenticalPayloadIsNotDirty()
        {
            var state = new ResourceEconomyHudState();
            Assert.That(state.UpdateFromPayload(Payload()), Is.True, "baseline apply");

            Assert.That(state.UpdateFromPayload(Payload()), Is.False,
                "the bridge re-serves the same payload every frame between 1 Hz syncs");
        }

        [TestCase(10001, 10000, 5, 0, false, TestName = "CreditsChanged")]
        [TestCase(10000, 10001, 5, 0, false, TestName = "TotalHarvestedChanged")]
        [TestCase(10000, 10000, 6, 0, false, TestName = "PowerProducedChanged")]
        [TestCase(10000, 10000, 5, 1, false, TestName = "PowerConsumedChanged")]
        [TestCase(10000, 10000, 5, 0, true, TestName = "LowPowerChanged")]
        public void UpdateFromPayload_AnyFieldChangeIsDirty(
            int credits,
            int totalHarvested,
            int produced,
            int consumed,
            bool lowPower)
        {
            var state = new ResourceEconomyHudState();
            Assert.That(state.UpdateFromPayload(Payload()), Is.True, "baseline apply");

            Assert.That(
                state.UpdateFromPayload(Payload(credits, totalHarvested, produced, consumed, lowPower)),
                Is.True,
                "a changed field is a changed panel");
        }

        [Test]
        public void Reset_ClearsHasStateAndNextPayloadIsDirty()
        {
            var state = new ResourceEconomyHudState();
            Assert.That(state.UpdateFromPayload(Payload()), Is.True);

            state.Reset();

            Assert.That(state.HasState, Is.False);
            Assert.That(state.Credits, Is.Zero);
            Assert.That(state.TotalHarvestedCredits, Is.Zero);
            Assert.That(state.PowerProduced, Is.Zero);
            Assert.That(state.PowerConsumed, Is.Zero);
            Assert.That(state.IsLowPower, Is.False);

            Assert.That(state.UpdateFromPayload(Payload()), Is.True,
                "after a reset even the identical payload is a change worth drawing");
        }

        [Test]
        public void UpdateFromBridge_RendersStartingCreditsAndPower()
        {
            var hud = CreateBuiltHud();
            Publish(Payload());

            Assert.That(hud.UpdateFromBridge(_bridge), Is.True, "the first sync is a change");
            Assert.That(hud.CreditsText.text, Is.EqualTo("$10000"));
            Assert.That(hud.PowerText.text, Is.EqualTo("⚡ 5 / 0"));
            Assert.That(hud.LowPowerIndicator.activeSelf, Is.False,
                "produced covers consumed, so the blackout warning stays off");
        }

        [Test]
        public void UpdateFromBridge_TogglesLowPowerIndicator()
        {
            var hud = CreateBuiltHud();

            Publish(Payload(credits: 9000, produced: 0, consumed: 10, lowPower: true));
            Assert.That(hud.UpdateFromBridge(_bridge), Is.True);
            Assert.That(hud.LowPowerIndicator.activeSelf, Is.True, "a deficit turns the warning on");

            Publish(Payload(credits: 9000));
            Assert.That(hud.UpdateFromBridge(_bridge), Is.True);
            Assert.That(hud.LowPowerIndicator.activeSelf, Is.False, "recovery turns the warning off");
        }

        [Test]
        public void UpdateFromBridge_IdenticalPayloadIsNoOp()
        {
            var hud = CreateBuiltHud();
            Publish(Payload());
            Assert.That(hud.UpdateFromBridge(_bridge), Is.True);

            var displayedCredits = hud.DisplayedCredits;
            var displayedPower = hud.DisplayedPower;
            var indicatorShown = hud.LowPowerIndicator.activeSelf;

            Publish(Payload());
            Assert.That(hud.UpdateFromBridge(_bridge), Is.False,
                "an unchanged sync is a skipped frame");

            // Reference equality, not string equality: the point is that no second
            // instance was formatted at all, which is OD-24's allocation half.
            Assert.That(ReferenceEquals(hud.DisplayedCredits, displayedCredits), Is.True,
                "no reformat happened — the same string instance is still displayed");
            Assert.That(ReferenceEquals(hud.DisplayedPower, displayedPower), Is.True);
            Assert.That(hud.LowPowerIndicator.activeSelf, Is.EqualTo(indicatorShown));
        }

        [Test]
        public void RegisterBlockingRects_RegistersPanelScreenRectAndReleases()
        {
            var hud = CreateBuiltHud();
            var blocker = new TacticalHudPointerBlocker();

            hud.RegisterBlockingRects(blocker);

            Assert.That(blocker.UsedCount, Is.EqualTo(1));
            Assert.That(blocker.BlockingCount, Is.EqualTo(1), "a built panel has positive area");

            var screenRect = blocker.GetScreenRect(0);
            Assert.That(screenRect.width, Is.GreaterThan(0f));
            Assert.That(screenRect.height, Is.GreaterThan(0f));
            Assert.That(blocker.IsPointerOverHud(screenRect.center), Is.True,
                "a click inside the panel is a HUD click");
            Assert.That(
                blocker.IsPointerOverHud(screenRect.center + new Vector2(screenRect.width + 100f, 0f)),
                Is.False,
                "a click to the right of the panel is a battlefield click");

            hud.Release();
            Assert.That(blocker.IsEmpty, Is.True, "the panel takes its rectangle with it");
        }

        [Test]
        public void UpdateFromBridge_UnchangedPayload_IsZeroGC()
        {
            var hud = CreateBuiltHud();
            Publish(Payload());
            Assert.That(hud.UpdateFromBridge(_bridge), Is.True, "warmup apply");

            // Statement-bodied lambda on purpose: a value-returning one binds the
            // generic Assert.That<T> overload and NUnit throws at runtime — the trap
            // the BlueprintCatalog suite documented.
            Assert.That(
                () => { hud.UpdateFromBridge(_bridge); },
                Is.Not.AllocatingGCMemory(),
                "OD-24: an unchanged frame must not format, write or allocate");
        }

        [Test]
        public void Build_AllTextRowsLieStrictlyInsidePanelBounds()
        {
            var hud = CreateBuiltHud();
            var panel = hud.PanelTransform;
            Assert.That(panel, Is.Not.Null);
            var panelHeight = panel.sizeDelta.y;
            Assert.That(panelHeight, Is.EqualTo(100f));

            var rows = new[]
            {
                hud.CreditsText,
                hud.PowerText,
                hud.LowPowerIndicator.GetComponent<Text>(),
            };

            for (var index = 0; index < rows.Length; index++)
            {
                Assert.That(rows[index], Is.Not.Null, $"row {index} Text component must exist");
                var rect = rows[index].rectTransform;
                Assert.That(rect.anchorMin, Is.EqualTo(new Vector2(0f, 1f)), $"{rows[index].name} must be top-left anchored");
                Assert.That(rect.anchorMax, Is.EqualTo(new Vector2(0f, 1f)), $"{rows[index].name} must be top-left anchored");
                Assert.That(rect.pivot, Is.EqualTo(new Vector2(0f, 1f)), $"{rows[index].name} must pivot from top-left");

                var top = rect.anchoredPosition.y;
                var bottom = top - rect.sizeDelta.y;
                Assert.That(
                    top,
                    Is.LessThan(0f),
                    $"{rows[index].name} anchoredPosition.y ({top:0.#}) must be negative to sit below the panel top edge");
                Assert.That(
                    bottom,
                    Is.GreaterThanOrEqualTo(-panelHeight),
                    $"{rows[index].name} bottom edge ({bottom:0.#}) must stay within the {panelHeight:0.#} px panel");
            }
        }

        private ResourceEconomyHudPresenter CreateBuiltHud()
        {
            var go = new GameObject("ResourceEconomyHudTests_Hud", typeof(RectTransform));
            _created.Add(go);

            var hud = go.AddComponent<ResourceEconomyHudPresenter>();
            Assert.That(hud.Build(), Is.True);
            return hud;
        }

        private void Publish(PlayerStateSyncPayload payload) =>
            _bridge.HandlePlayerStateSync(_endpoint, payload, 0);

        private static PlayerStateSyncPayload Payload(
            int credits = 10000,
            int totalHarvested = 10000,
            int produced = 5,
            int consumed = 0,
            bool lowPower = false) => new PlayerStateSyncPayload(
            PayloadVersion,
            SyncTick,
            new PlayerId(TestPlayer),
            credits,
            totalHarvested,
            produced,
            consumed,
            lowPower);

        /// <summary>
        /// A carrier that does nothing. <c>HandlePlayerStateSync</c> only null-checks
        /// the endpoint built on it and the tests never pump, so every member is a
        /// refusal nothing in these tests can reach.
        /// </summary>
        private sealed class StubCarrier : INetworkCarrier
        {
            public TransportMetrics Metrics { get; } = new TransportMetrics();

            public ITransportClock Clock { get; } = new SystemTransportClock();

            public int EventQueueDepth => 0;

            public void StartServer()
            {
            }

            public int ConnectToServer(string host, int port) => 1;

            public bool Send(
                int connectionId,
                TransportChannel channel,
                byte[] data,
                int offset,
                int length) => true;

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
                transportEvent = default;
                return false;
            }

            public void ReturnEventBuffer(byte[] buffer)
            {
            }

            public void Dispose()
            {
            }
        }
    }
}
