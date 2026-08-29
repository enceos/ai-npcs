using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Reflection;

namespace AI_NPCs
{
    /// <summary>
    /// Captures the world position represented by the local player's cursor. Sonar-space
    /// takes priority while the pointer is inside the visible sonar circle; otherwise the
    /// regular gameplay camera cursor is used. Lua associates the latest sample with a
    /// parameterless SWIM_TO_COORDINATES order.
    /// </summary>
    [HarmonyPatch]
    public static class SonarCursorTargetBridge
    {
        private static readonly MethodInfo GetTransducerPosMethod =
            AccessTools.Method(typeof(Sonar), "GetTransducerPos");
        private static readonly FieldInfo SonarViewField =
            AccessTools.Field(typeof(Sonar), "sonarView");

        public static float TargetX { get; private set; }
        public static float TargetY { get; private set; }
        public static ushort SonarItemId { get; private set; }
        public static string TargetKind { get; private set; } = "none";
        public static long SampleSerial { get; private set; }
        public static double LastSampleTime { get; private set; } = double.NegativeInfinity;
        public static string LastStatus { get; private set; } = "no capture attempted";

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(Sonar),
                "DrawSonar",
                new[] { typeof(SpriteBatch), typeof(Rectangle) });
        }

        public static bool HasFreshTarget(double maxAgeSeconds)
        {
            if (maxAgeSeconds < 0.0) { return false; }
            double age = Timing.TotalTime - LastSampleTime;
            return age >= 0.0 && age <= maxAgeSeconds &&
                   IsFinite(TargetX) && IsFinite(TargetY);
        }

        /// <summary>
        /// Captures from the selected sonar when the pointer is inside its display,
        /// otherwise falls back to the ordinary world position under the game cursor.
        /// </summary>
        public static bool TryCaptureFromControlledView()
        {
            if (TryCaptureFromControlledSonar()) { return true; }
            string sonarStatus = LastStatus;
            if (TryCaptureFromWorldCursor()) { return true; }
            string worldStatus = LastStatus;
            return Fail("sonar=" + sonarStatus + "; world=" + worldStatus);
        }

        /// <summary>
        /// Refreshes the target directly from the currently selected sonar UI. Lua calls
        /// this before publishing its periodic sample and again when an order starts, so
        /// capture does not depend solely on the Harmony draw postfix having run first.
        /// </summary>
        public static bool TryCaptureFromControlledSonar()
        {
            try
            {
                Character controlled = Character.Controlled;
                if (controlled == null) { return Fail("no controlled character"); }

                Item selectedItem = controlled.SelectedItem;
                if (selectedItem == null) { return Fail("no selected item"); }

                Sonar sonar = selectedItem.GetComponent<Sonar>();
                if (sonar == null)
                {
                    foreach (MapEntity linkedEntity in selectedItem.linkedTo)
                    {
                        if (linkedEntity is not Item linkedItem) { continue; }
                        sonar = linkedItem.GetComponent<Sonar>();
                        if (sonar != null) { break; }
                    }
                }
                if (sonar == null) { return Fail("selected item has no linked sonar"); }
                if (SonarViewField?.GetValue(sonar) is not GUICustomComponent sonarView)
                {
                    return Fail("sonar view unavailable");
                }

                return TryCapture(sonar, sonarView.Rect, requireSelectedSonar: false);
            }
            catch (Exception ex)
            {
                return Fail("active capture error: " + ex.GetType().Name);
            }
        }

        public static bool TryCaptureFromWorldCursor()
        {
            try
            {
                if (Character.Controlled == null) { return Fail("no controlled character"); }
                Camera camera = Screen.Selected?.Cam;
                if (camera == null) { return Fail("game camera unavailable"); }

                Vector2 worldTarget = camera.ScreenToWorld(PlayerInput.MousePosition);
                if (!IsFinite(worldTarget.X) || !IsFinite(worldTarget.Y))
                {
                    return Fail("world cursor target is not finite");
                }

                return StoreTarget(worldTarget, 0, "world");
            }
            catch (Exception ex)
            {
                return Fail("world cursor capture error: " + ex.GetType().Name);
            }
        }

        [HarmonyPostfix]
        private static void DrawSonarPostfix(Sonar __instance, Rectangle rect)
        {
            TryCapture(__instance, rect, requireSelectedSonar: true);
        }

        private static bool TryCapture(Sonar sonar, Rectangle rect, bool requireSelectedSonar)
        {
            try
            {
                Character controlled = Character.Controlled;
                if (controlled?.SelectedItem == null || sonar?.Item == null)
                {
                    return Fail("controlled character or selected sonar unavailable");
                }
                if (requireSelectedSonar &&
                    controlled.SelectedItem != sonar.Item &&
                    !controlled.SelectedItem.linkedTo.Contains(sonar.Item))
                {
                    return Fail("drawn sonar is not selected");
                }

                Vector2 mouse = PlayerInput.MousePosition;
                Vector2 center = new Vector2(rect.Center.X, rect.Center.Y);
                Vector2 displayDelta = mouse - center;
                float displayRadius = sonar.DisplayRadius;
                float displayScale = sonar.DisplayScale;
                if (rect.Width <= 0 || rect.Height <= 0) { return Fail("sonar view has no size"); }
                if (displayRadius <= 0.0f)
                {
                    displayRadius = (rect.Width / 2.0f) * 0.8f;
                }
                if (displayScale <= 0.000001f) { return Fail("sonar display scale unavailable"); }
                if (displayDelta.LengthSquared() > displayRadius * displayRadius)
                {
                    return Fail("cursor outside sonar circle");
                }
                if (GetTransducerPosMethod == null) { return Fail("transducer method unavailable"); }

                object result = GetTransducerPosMethod.Invoke(sonar, null);
                if (result is not Vector2 transducerOrigin)
                {
                    return Fail("transducer position unavailable");
                }

                displayDelta.Y = -displayDelta.Y;
                Vector2 worldTarget =
                    transducerOrigin +
                    sonar.DisplayOffset +
                    displayDelta / displayScale;
                if (!IsFinite(worldTarget.X) || !IsFinite(worldTarget.Y))
                {
                    return Fail("calculated target is not finite");
                }

                return StoreTarget(worldTarget, (ushort)sonar.Item.ID, "sonar");
            }
            catch (Exception ex)
            {
                return Fail("capture error: " + ex.GetType().Name);
            }
        }

        private static bool StoreTarget(Vector2 worldTarget, ushort sonarItemId, string targetKind)
        {
            TargetX = worldTarget.X;
            TargetY = worldTarget.Y;
            SonarItemId = sonarItemId;
            TargetKind = targetKind;
            LastSampleTime = Timing.TotalTime;
            SampleSerial++;
            LastStatus = "captured " + targetKind + " cursor";
            return true;
        }

        private static bool Fail(string status)
        {
            LastStatus = status;
            return false;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
