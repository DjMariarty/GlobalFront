using GlobalFront.Core.Structures;
using UnityEngine;

namespace GlobalFront.Client.Placement
{
    /// <summary>
    /// The building placement ghost (ТЗ 6.1-B): one flat quad on the ground plane,
    /// sized to the active footprint, tinted green where the placement controller
    /// says the cell is buildable and red where it is not, hidden whenever no
    /// placement is in progress.
    ///
    /// A dumb view on purpose — every decision comes from
    /// <see cref="BuildingPlacementController.ManualUpdate"/> through
    /// <see cref="Present"/>. Like the selection marquee it writes nothing on an
    /// unchanged frame: position, scale, colour and the renderer toggle are each
    /// compared before they are assigned, because a Graphic or Transform write
    /// dirties the scene even when the value is the same.
    ///
    /// Fully procedural: one shared static unit quad, one material from a builtin
    /// shader, no prefab, no asset dependency.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BuildingPlacementGhostView : MonoBehaviour
    {
        /// <summary>Height the ghost floats above the walkable plane, in metres.</summary>
        public const float GhostHeightMetres = 0.05f;

        /// <summary>The buildable tint. Half alpha — the terrain must read through it.</summary>
        public static readonly Color ValidColor = new Color(0.30f, 0.90f, 0.40f, 0.50f);

        /// <summary>The blocked tint (overlap, out of map, or not enough credits).</summary>
        public static readonly Color InvalidColor = new Color(0.90f, 0.30f, 0.25f, 0.50f);

        private static Mesh _sharedQuad;

        private GameObject _quadObject;
        private Transform _quad;
        private MeshRenderer _renderer;
        private Material _material;

        private bool _visible;
        private Color _color;

        /// <summary>True while the ghost is on screen.</summary>
        public bool IsVisible => _visible;

        /// <summary>The tint currently applied, for tests that assert green/red.</summary>
        public Color CurrentColor => _color;

        /// <summary>The ghost quad's transform, for tests that assert cell snapping.</summary>
        public Transform QuadTransform => _quad;

        /// <summary>Creates the quad and its material, once. Idempotent, like every Build in this layer.</summary>
        public bool Build()
        {
            if (_quadObject != null)
            {
                return true;
            }

            _quadObject = new GameObject("BuildingPlacementGhostQuad", typeof(MeshFilter), typeof(MeshRenderer));
            _quadObject.transform.SetParent(transform, false);
            _quadObject.layer = gameObject.layer;

            var filter = _quadObject.GetComponent<MeshFilter>();
            filter.sharedMesh = GetOrCreateSharedQuad();

            _renderer = _quadObject.GetComponent<MeshRenderer>();
            _material = CreateMaterial();
            if (_material != null)
            {
                _renderer.sharedMaterial = _material;
            }

            _renderer.enabled = false;
            _quad = _quadObject.transform;
            _visible = false;
            return true;
        }

        /// <summary>
        /// Draws the ghost for one cell of the 500 mm grid, or hides it. Every write
        /// is guarded by a compare so a steady-state placing frame mutates nothing.
        /// </summary>
        public void Present(
            bool visible,
            int gridCellX,
            int gridCellZ,
            int footprintWidthCells,
            int footprintHeightCells,
            bool valid)
        {
            if (!visible || _quad == null)
            {
                Hide();
                return;
            }

            // Audit finding 08 (P1), subpackage 2A: the shared integer
            // cell→centre mapping (SnapGrid.GridCellToCenterMm) resolves the
            // exact millimetre centre the server builds at; the view converts
            // to metres. Size comes from the footprint and the grid step. The
            // view only displays — the controller owns the validity decision.
            int stepMm = SnapGrid.DefaultSnapStepMm;
            var centerMm = SnapGrid.GridCellToCenterPointMm(gridCellX, gridCellZ, stepMm);
            var position = new Vector3(
                centerMm.X / 1000f, GhostHeightMetres, centerMm.Z / 1000f);
            var scale = new Vector3(
                footprintWidthCells * stepMm / 1000f, 1f, footprintHeightCells * stepMm / 1000f);
            var color = valid ? ValidColor : InvalidColor;

            if (!_visible || _quad.localPosition != position)
            {
                _quad.localPosition = position;
            }

            if (!_visible || _quad.localScale != scale)
            {
                _quad.localScale = scale;
            }

            if (!_visible || _color != color)
            {
                _color = color;
                if (_material != null)
                {
                    _material.color = color;
                }
            }

            if (!_visible)
            {
                _visible = true;
                if (_renderer != null)
                {
                    _renderer.enabled = true;
                }
            }
        }

        /// <summary>Takes the ghost off screen. A steady hidden frame does nothing.</summary>
        public void Hide()
        {
            if (!_visible)
            {
                return;
            }

            _visible = false;
            if (_renderer != null)
            {
                _renderer.enabled = false;
            }
        }

        private void OnDestroy()
        {
            if (_material != null)
            {
#if UNITY_EDITOR
                DestroyImmediate(_material);
#else
                Destroy(_material);
#endif
                _material = null;
            }
        }

        private static Mesh GetOrCreateSharedQuad()
        {
            if (_sharedQuad != null)
            {
                return _sharedQuad;
            }

            // One unit quad on the XZ plane; the transform's scale stretches it to
            // the footprint. Winding faces up, though the sprite shader culls off
            // anyway — a ghost seen from underneath is the least of a bad angle's
            // problems.
            _sharedQuad = new Mesh
            {
                name = "BuildingPlacementGhostQuad",
                vertices = new[]
                {
                    new Vector3(-0.5f, 0f, -0.5f),
                    new Vector3(0.5f, 0f, -0.5f),
                    new Vector3(0.5f, 0f, 0.5f),
                    new Vector3(-0.5f, 0f, 0.5f),
                },
                triangles = new[] { 0, 3, 2, 0, 2, 1 },
                normals = new[]
                {
                    Vector3.up, Vector3.up, Vector3.up, Vector3.up,
                },
                uv = new[]
                {
                    new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f),
                },
            };
            return _sharedQuad;
        }

        private static Material CreateMaterial()
        {
            // Sprites/Default is transparent, textureless-friendly and renders under
            // URP; the URP unlit shader is the fallback and the null case leaves the
            // renderer with Unity's default material — visual only, the controller's
            // state is what tests assert.
            var shader = Shader.Find("Sprites/Default");
            if (shader == null)
            {
                shader = Shader.Find("Universal Render Pipeline/Unlit");
            }

            if (shader == null)
            {
                return null;
            }

            var material = new Material(shader)
            {
                mainTexture = Texture2D.whiteTexture,
            };
            return material;
        }
    }
}
