using UnityEngine;
using UnityEngine.EventSystems;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// Guarantees the scene carries a working uGUI event system (ТЗ 6.1-D) — the one
    /// thing between a player's click and a <c>Button.onClick</c>.
    ///
    /// Every HUD canvas of the slice is built programmatically, and none of them
    /// shipped with an <see cref="EventSystem"/>: clicks on the build menu, the
    /// production menu and the Stop button silently landed nowhere. The module is
    /// the Input System one (<c>InputSystemUIInputModule</c>) because the project
    /// runs on <c>com.unity.inputsystem</c> — a standalone module would raise the
    /// "both modules active" conflict and drop every second click.
    ///
    /// Deliberately not a MonoBehaviour: a one-shot idempotent guarantee the runner
    /// invokes while building its interface.
    /// </summary>
    public static class EventSystemHelper
    {
        /// <summary>The scene-wide event system object's name.</summary>
        public const string EventSystemObjectName = "EventSystem";

        /// <summary>
        /// Creates the event system when the scene has none. Idempotent: a scene
        /// that already carries one (or a bootstrap that calls this twice) keeps the
        /// existing system untouched.
        /// </summary>
        public static void EnsureEventSystem()
        {
            if (EventSystem.current != null)
            {
                return;
            }

            var eventSystemObject = new GameObject(
                EventSystemObjectName,
                typeof(EventSystem),
                typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule));
            if (Application.isPlaying)
            {
                // Survive scene loads across the menu → play-mode transition.
                Object.DontDestroyOnLoad(eventSystemObject);
            }
        }
    }
}
