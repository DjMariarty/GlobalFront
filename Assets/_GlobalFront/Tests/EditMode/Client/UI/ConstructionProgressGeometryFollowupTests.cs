using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
// Extends NUnit's ConstraintExpression with AllocatingGCMemory.
using ConstraintsIs = UnityEngine.TestTools.Constraints.Is;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.UI
{
    /// <summary>
    /// Audit followup 3A P2 (item 20): the construction progress bar must
    /// change its actual geometry (a sprite-less Image ignores fillAmount).
    /// With a 108-unit background the anchored width is 0, 46.332, 54 and
    /// 107.892 for 0, 429, 500 and 999 per-mille, without reallocating on
    /// steady updates.
    /// </summary>
    [TestFixture]
    public sealed class ConstructionProgressGeometryFollowupTests
    {
        private const float BackgroundWidth = 108f;
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);

        private readonly List<GameObject> _created = new List<GameObject>();
        private GameObject _root;
        private UnitViewPool _pool;
        private ProductionMenuPresenter _menu;
        private RecordingSink _sink;

        private sealed class RecordingSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();
            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("ConstructionProgressGeometryFollowup_Root");
            _created.Add(_root);
            _pool = new UnitViewPool(_root.transform);
            var world = new ClientReplicationWorld(32);
            var buffer = new UnitViewTickBuffer(32, 0.05);
            var binder = new UnitViewBinder(_pool, world, buffer);
            var selection = new UnitSelectionController(
                binder, world, new PlayerId(1), blueprints: Catalog);

            var menuObject = new GameObject("ConstructionProgressGeometryFollowup_Menu");
            _created.Add(menuObject);
            _menu = menuObject.AddComponent<ProductionMenuPresenter>();
            Assert.That(_menu.Build(), Is.True);
            _sink = new RecordingSink();
            _menu.Configure(Catalog, selection, _sink);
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
        }

        private void SyncProgress(int milli)
        {
            _menu.Sync(
                true,
                new EntityId(10),
                BarracksBlueprint,
                OwnedBuildingStatus.Construction,
                milli,
                credits: 10_000,
                hasDigest: false,
                digest: default);
            Canvas.ForceUpdateCanvases();
        }

        [TestCase(0, 0f)]
        [TestCase(429, 46.332f)]
        [TestCase(500, 54f)]
        [TestCase(999, 107.892f)]
        public void ConstructionProgressFill_ActualWidthMatchesPerMille(int milli, float expectedWidth)
        {
            SyncProgress(milli);
            var fill = _menu.ConstructionProgressFill;
            Assert.That(fill, Is.Not.Null);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Construction));
            Assert.That(_menu.ConstructionProgressMilli, Is.EqualTo(milli));
            Assert.That(_menu.ConstructionProgressLabel.text, Is.EqualTo(milli + "/1000"));

            var rect = fill.rectTransform;
            var backgroundWidth = ((RectTransform)rect.parent).rect.width;
            Assert.That(backgroundWidth, Is.EqualTo(BackgroundWidth).Within(0.01f));
            Assert.That(rect.rect.width, Is.EqualTo(expectedWidth).Within(0.05f),
                "the drawn bar uses anchorMax.x geometry, not the ignored fillAmount");
            Assert.That(fill.GetPixelAdjustedRect().width, Is.EqualTo(expectedWidth).Within(0.05f));
        }

        [Test]
        public void ConstructionProgress_UpdatesAnchorWithoutReallocation_AndKeepsExactLabel()
        {
            SyncProgress(429);
            var fillTransform = _menu.ConstructionProgressFill.rectTransform;
            Assert.That(fillTransform.anchorMin, Is.EqualTo(Vector2.zero));
            Assert.That(fillTransform.offsetMin, Is.EqualTo(Vector2.zero));
            Assert.That(fillTransform.offsetMax, Is.EqualTo(Vector2.zero));
            Assert.That(fillTransform.anchorMax.x, Is.EqualTo(0.429f).Within(0.0001f));
            Assert.That(fillTransform.rect.width, Is.EqualTo(46.332f).Within(0.05f));

            // Warm the cached string/anchor path before measuring.
            SyncProgress(500);
            Assert.That(() =>
            {
                _menu.Sync(
                    true, new EntityId(10), BarracksBlueprint,
                    OwnedBuildingStatus.Construction, 999,
                    credits: 10_000, hasDigest: false, digest: default);
            }, Is.Not.AllocatingGCMemory(), "progress updates must not allocate");

            Canvas.ForceUpdateCanvases();
            Assert.That(ReferenceEquals(fillTransform, _menu.ConstructionProgressFill.rectTransform), Is.True);
            Assert.That(_menu.ConstructionProgressLabel.text, Is.EqualTo("999/1000"));
            Assert.That(fillTransform.rect.width, Is.EqualTo(107.892f).Within(0.05f));
        }
    }
}
